using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AutomaticChiselling
{
    internal readonly struct VoxLocalReadiness
    {
        internal VoxLocalReadiness(string executablePath)
        {
            ExecutablePath = executablePath ?? "";
            Available = ExecutablePath.Length > 0;
        }

        internal bool Available { get; }
        internal string ExecutablePath { get; }
    }

    internal static class VoxLocalClient
    {
        internal const int MaxResponseBytes = 512 * 1024;
        internal const int MaxStderrBytes = 64 * 1024;
        internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan AbortGrace = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan CleanupObserve = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan CleanupWait = TimeSpan.FromSeconds(2);

        private const string MissingMessage = "Local Claude Code CLI was not found.";
        private const string StartFailedMessage = "Local Claude Code failed to start.";
        private const string FailedMessage = "Local Claude Code generation failed.";
        private const string EmptyMessage = "Local Claude Code returned an empty response.";
        private const string TooLargeMessage = "Local Claude Code response exceeds the size limit.";
        private const string TimeoutMessage = "Local Claude Code generation timed out.";

        internal interface IVoxLocalProcess : IDisposable
        {
            Stream StandardInput { get; }
            Stream StandardOutput { get; }
            Stream StandardError { get; }
            int ExitCode { get; }
            Task WaitForExitAsync(CancellationToken cancellationToken);
            void Kill();
        }

        internal static VoxLocalReadiness CheckReadiness()
            => new(ResolveExecutable());

        internal static string ResolveExecutable()
            => ResolveExecutable(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetEnvironmentVariable("PATH") ?? "",
                OperatingSystem.IsWindows());

        internal static string ResolveExecutable(string homeDirectory, string pathVariable, bool isWindows)
        {
            string fileName = isWindows ? "claude.exe" : "claude";
            string home = ExistingPath(homeDirectory, fileName, ".local", "bin");
            if (home != null)
                return home;

            if (!string.IsNullOrWhiteSpace(pathVariable))
            {
                foreach (string entry in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string directory = entry.Trim().Trim('"');
                    if (directory.Length == 0 || !Path.IsPathFullyQualified(directory)) continue;
                    string candidate = ExistingPath(directory, fileName);
                    if (candidate != null)
                        return candidate;
                }
            }
            return null;
        }

        private static string ExistingPath(string directory, string fileName, params string[] subdirectories)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
                return null;
            try
            {
                string candidate = directory;
                foreach (string part in subdirectories)
                    candidate = Path.Combine(candidate, part);
                candidate = Path.GetFullPath(Path.Combine(candidate, fileName));
                return File.Exists(candidate) ? candidate : null;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public static Task<string> GenerateAsync(string model, string prompt, CancellationToken ct)
        {
            string modelName = ValidateModel(model);
            ValidatePrompt(prompt);
            string executable = ResolveExecutable() ?? throw new InvalidOperationException(MissingMessage);
            return GenerateCoreAsync(executable, modelName, prompt, ct, StartSystemProcess, DefaultTimeout, Path.GetTempPath());
        }

        internal static Task<string> GenerateAsync(
            string executablePath,
            string model,
            string prompt,
            CancellationToken ct,
            Func<ProcessStartInfo, IVoxLocalProcess> launch,
            TimeSpan timeout,
            string tempRoot)
        {
            string modelName = ValidateModel(model);
            ValidatePrompt(prompt);
            if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath))
                throw new InvalidOperationException(MissingMessage);
            return GenerateCoreAsync(executablePath, modelName, prompt, ct, launch, timeout, tempRoot);
        }

        private static async Task<string> GenerateCoreAsync(
            string executablePath,
            string modelName,
            string prompt,
            CancellationToken ct,
            Func<ProcessStartInfo, IVoxLocalProcess> launch,
            TimeSpan timeout,
            string tempRoot)
        {
            if (launch == null) throw new ArgumentNullException(nameof(launch));
            if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(timeout));
            ct.ThrowIfCancellationRequested();

            string isolatedDirectory = CreateIsolatedDirectory(tempRoot);
            IVoxLocalProcess process = null;
            Stream stdinStream = null;
            Stream stdoutStream = null;
            Stream stderrStream = null;
            int stdinClosed = 0;
            Action closeStdin = () =>
            {
                if (Interlocked.Exchange(ref stdinClosed, 1) != 0) return;
                CloseQuietly(stdinStream);
            };
            Action startCleanup = () => { };
            Task cleanupTask = null;
            try
            {
                ProcessStartInfo startInfo = CreateStartInfo(executablePath, isolatedDirectory, modelName);
                try
                {
                    process = launch(startInfo);
                    if (process == null)
                        throw new InvalidOperationException(StartFailedMessage);
                    int cleanupStarted = 0;
                    startCleanup = () =>
                    {
                        if (Interlocked.Exchange(ref cleanupStarted, 1) != 0) return;
                        cleanupTask = Task.Run(async () =>
                        {
                            try
                            {
                                KillQuietly(process);
                                closeStdin();
                                CloseQuietly(stdoutStream);
                                CloseQuietly(stderrStream);
                                await WaitForExitAfterKillAsync(process).ConfigureAwait(false);
                            }
                            finally
                            {
                                try { process.Dispose(); } catch { }
                                DeleteDirectoryQuietly(isolatedDirectory);
                            }
                        });
                        ObserveTask(cleanupTask);
                    };
                    stdinStream = process.StandardInput;
                    stdoutStream = process.StandardOutput;
                    stderrStream = process.StandardError;
                }
                catch (Exception)
                {
                    throw new InvalidOperationException(StartFailedMessage);
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeout);
                CancellationToken workCt = timeoutCts.Token;

                var state = new LocalRunState();
                var abortSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Action signalAbort = () => abortSignal.TrySetResult(true);

                byte[] input = Encoding.UTF8.GetBytes(prompt);
                Task writeTask = WriteInputQuietlyAsync(stdinStream, input, workCt, signalAbort, closeStdin, state);
                Task outTask = ReadBoundedQuietlyAsync(stdoutStream, MaxResponseBytes, workCt, signalAbort, result => state.Stdout = result);
                Task errTask = ReadBoundedQuietlyAsync(stderrStream, MaxStderrBytes, workCt, signalAbort, result => state.Stderr = result);
                Task waitTask = WaitQuietlyAsync(process, workCt, signalAbort, state);
                Task allTask = Task.WhenAll(new Task[] { writeTask, outTask, errTask, waitTask });
                ObserveTask(writeTask);
                ObserveTask(outTask);
                ObserveTask(errTask);
                ObserveTask(waitTask);
                ObserveTask(allTask);

                using var registration = workCt.Register(signalAbort);

                bool interrupted = false;
                Task winner = await Task.WhenAny(allTask, abortSignal.Task).ConfigureAwait(false);
                if (winner != allTask)
                {
                    interrupted = true;
                    startCleanup();
                    await WaitBoundedAsync(allTask, AbortGrace).ConfigureAwait(false);
                }

                if (ct.IsCancellationRequested)
                    throw new OperationCanceledException(ct);
                if (interrupted && timeoutCts.IsCancellationRequested)
                    throw new TimeoutException(TimeoutMessage);

                StreamReadResult stdout = state.Stdout;
                StreamReadResult stderr = state.Stderr;
                bool failed = !allTask.IsCompleted
                    || state.WriteError != null
                    || state.WaitError != null
                    || stdout == null || stdout.Error != null
                    || stderr == null || stderr.Error != null;
                if (timeoutCts.IsCancellationRequested && failed)
                    throw new TimeoutException(TimeoutMessage);
                if (stdout?.Error is VoxLocalOversizeException || stderr?.Error is VoxLocalOversizeException)
                    throw new InvalidOperationException(TooLargeMessage);
                if (failed)
                    throw new InvalidOperationException(FailedMessage);

                int exitCode;
                try
                {
                    exitCode = process.ExitCode;
                }
                catch (Exception)
                {
                    throw new InvalidOperationException(FailedMessage);
                }
                if (exitCode != 0)
                    throw new InvalidOperationException(FailedMessage);

                string text = Encoding.UTF8.GetString(stdout.Data ?? Array.Empty<byte>());
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidOperationException(EmptyMessage);
                return text;
            }
            finally
            {
                if (process != null)
                {
                    startCleanup();
                    if (cleanupTask != null)
                        await WaitBoundedAsync(cleanupTask, CleanupObserve).ConfigureAwait(false);
                    else
                        DeleteDirectoryQuietly(isolatedDirectory);
                }
                else
                {
                    DeleteDirectoryQuietly(isolatedDirectory);
                }
            }
        }

        private static ProcessStartInfo CreateStartInfo(string executablePath, string workingDirectory, string modelName)
        {
            var info = new ProcessStartInfo
            {
                FileName = executablePath,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            info.Environment["CLAUDE_CODE_SUBPROCESS_ENV_SCRUB"] = "1";
            info.ArgumentList.Add("--print");
            info.ArgumentList.Add("--safe-mode");
            info.ArgumentList.Add("--restricted");
            info.ArgumentList.Add("--strict-mcp-config");
            info.ArgumentList.Add("--mcp-config");
            info.ArgumentList.Add("{\"mcpServers\":{}}");
            info.ArgumentList.Add("--tools");
            info.ArgumentList.Add("");
            info.ArgumentList.Add("--output-format");
            info.ArgumentList.Add("text");
            info.ArgumentList.Add("--permission-mode");
            info.ArgumentList.Add("dontAsk");
            info.ArgumentList.Add("--permission-prompts");
            info.ArgumentList.Add("none");
            info.ArgumentList.Add("--no-session-persistence");
            info.ArgumentList.Add("--disable-slash-commands");
            if (modelName != null)
            {
                info.ArgumentList.Add("--model");
                info.ArgumentList.Add(modelName);
            }
            return info;
        }

        private static string ValidateModel(string model)
        {
            if (string.IsNullOrWhiteSpace(model)) return null;
            string value = model.Trim();
            if (value.Length > 256)
                throw new ArgumentException("The model name is too long.", nameof(model));
            if (value[0] == '-')
                throw new ArgumentException("The model name contains invalid characters.", nameof(model));
            foreach (char c in value)
            {
                if (c < 0x21 || c > 0x7E)
                    throw new ArgumentException("The model name contains invalid characters.", nameof(model));
            }
            return value;
        }

        private static void ValidatePrompt(string prompt)
        {
            if (string.IsNullOrWhiteSpace(prompt))
                throw new ArgumentException("A prompt is required.", nameof(prompt));
            if (Encoding.UTF8.GetByteCount(prompt) > VoxAiClient.MaxPromptBytes)
                throw new ArgumentException("The prompt exceeds the size limit.", nameof(prompt));
        }

        private static string CreateIsolatedDirectory(string tempRoot)
        {
            try
            {
                string root = string.IsNullOrWhiteSpace(tempRoot) ? Path.GetTempPath() : tempRoot;
                root = Path.GetFullPath(root);
                string path = Path.Combine(root, "autochisel-local-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(path);
                return path;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                throw new InvalidOperationException(StartFailedMessage);
            }
        }

        private static void DeleteDirectoryQuietly(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch { }
        }

        private sealed class LocalRunState
        {
            internal volatile Exception WriteError;
            internal volatile Exception WaitError;
            internal volatile StreamReadResult Stdout;
            internal volatile StreamReadResult Stderr;
        }

        private static async Task WriteInputQuietlyAsync(
            Stream input, byte[] bytes, CancellationToken ct, Action signalAbort, Action closeInput, LocalRunState state)
        {
            try
            {
                await input.WriteAsync(bytes.AsMemory(0, bytes.Length), ct).ConfigureAwait(false);
                await input.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                state.WriteError = ex;
                signalAbort();
            }
            finally
            {
                try
                {
                    await Task.Run(closeInput).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (state.WriteError == null)
                        state.WriteError = ex;
                    signalAbort();
                }
            }
        }

        private sealed class StreamReadResult
        {
            internal byte[] Data;
            internal Exception Error;
        }

        private sealed class VoxLocalOversizeException : Exception
        {
        }

        private static async Task ReadBoundedQuietlyAsync(
            Stream stream, int maxBytes, CancellationToken ct, Action signalAbort, Action<StreamReadResult> store)
        {
            try
            {
                byte[] data = await ReadBoundedAsync(stream, maxBytes, ct).ConfigureAwait(false);
                store(new StreamReadResult { Data = data });
            }
            catch (Exception ex)
            {
                store(new StreamReadResult { Error = ex });
                signalAbort();
            }
        }

        private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
        {
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[4096];
            while (true)
            {
                int read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct).ConfigureAwait(false);
                if (read <= 0) break;
                if (buffer.Length + read > maxBytes)
                    throw new VoxLocalOversizeException();
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }

        private static async Task WaitQuietlyAsync(
            IVoxLocalProcess process, CancellationToken ct, Action signalAbort, LocalRunState state)
        {
            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                state.WaitError = ex;
                signalAbort();
            }
        }

        private static void CloseQuietly(Stream stream)
        {
            if (stream == null) return;
            try { stream.Dispose(); } catch { }
        }

        private static void ObserveTask(Task task)
        {
            if (task == null) return;
            _ = task.ContinueWith(
                t => { _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        private static async Task WaitBoundedAsync(Task task, TimeSpan timeout)
        {
            if (task == null || task.IsCompleted) return;
            using var cts = new CancellationTokenSource();
            Task delay = Task.Delay(timeout, cts.Token);
            Task winner = await Task.WhenAny(task, delay).ConfigureAwait(false);
            if (winner == task) cts.Cancel();
            ObserveTask(delay);
        }

        private static async Task WaitForExitAfterKillAsync(IVoxLocalProcess process)
        {
            Task wait = null;
            try
            {
                wait = process.WaitForExitAsync(CancellationToken.None);
            }
            catch { }
            if (wait == null || wait.IsCompleted) return;
            ObserveTask(wait);
            using var cts = new CancellationTokenSource();
            Task delay = Task.Delay(CleanupWait, cts.Token);
            Task winner = await Task.WhenAny(wait, delay).ConfigureAwait(false);
            if (winner == wait) cts.Cancel();
            ObserveTask(delay);
        }

        private static void KillQuietly(IVoxLocalProcess process)
        {
            if (process == null) return;
            try { process.Kill(); } catch { }
        }

        private static IVoxLocalProcess StartSystemProcess(ProcessStartInfo startInfo)
            => new SystemVoxLocalProcess(startInfo);

        private sealed class SystemVoxLocalProcess : IVoxLocalProcess
        {
            private readonly Process _process;

            internal SystemVoxLocalProcess(ProcessStartInfo startInfo)
            {
                _process = new Process { StartInfo = startInfo };
                if (!_process.Start())
                {
                    _process.Dispose();
                    throw new InvalidOperationException(StartFailedMessage);
                }
            }

            public Stream StandardInput => _process.StandardInput.BaseStream;
            public Stream StandardOutput => _process.StandardOutput.BaseStream;
            public Stream StandardError => _process.StandardError.BaseStream;
            public int ExitCode => _process.ExitCode;

            public Task WaitForExitAsync(CancellationToken cancellationToken)
                => _process.WaitForExitAsync(cancellationToken);

            public void Kill()
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }

            public void Dispose() => _process.Dispose();
        }
    }
}
