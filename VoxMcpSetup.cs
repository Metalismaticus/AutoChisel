using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AutomaticChiselling;

public sealed class VoxMcpClientSetup
{
    public bool Ready { get; set; }
    public string Error { get; set; }
    public string BridgePath { get; set; }
    public string Command { get; set; }
    public string[] Args { get; set; }
    public string ConfigJson { get; set; }
}

/// <summary>Installs the packaged stdio bridge into a private stable location and self-checks it.</summary>
public static class VoxMcpSetup
{
    public const int LayoutVersion = 1;
    const string AssetPrefix = "assets/chiselreborn/mcp/bridge/v1/";
    const string DllName = "AutoChisel.McpBridge.dll";
    const string RuntimeConfigName = "AutoChisel.McpBridge.runtimeconfig.json";
    const string DepsName = "AutoChisel.McpBridge.deps.json";
    const int MaxDllBytes = 16 * 1024 * 1024;
    const int MaxJsonBytes = 1024 * 1024;
    const int SelfCheckTimeoutMs = 10000;
    const int SetupLockTimeoutMs = 1500;

    sealed class AssetSpec
    {
        public string Name;
        public int MaxBytes;
        public bool RequireDll;
        public bool RequireRuntimeConfig;
    }

    sealed class InstallState
    {
        public readonly Dictionary<string, string> Temps = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Backups = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly List<string> Moved = new List<string>();
    }

    static readonly AssetSpec[] Assets =
    {
        new AssetSpec { Name = DllName, MaxBytes = MaxDllBytes, RequireDll = true },
        new AssetSpec { Name = RuntimeConfigName, MaxBytes = MaxJsonBytes, RequireRuntimeConfig = true },
        new AssetSpec { Name = DepsName, MaxBytes = MaxJsonBytes }
    };

    public static string InstalledDirectory
    {
        get
        {
            string root = ResolveRoot();
            return Path.Combine(root, "bridge", "v" + LayoutVersion.ToString(CultureInfo.InvariantCulture));
        }
    }

    public static string InstalledBridgePath
    {
        get { return Path.Combine(InstalledDirectory, DllName); }
    }

    public static bool IsSupported
    {
        get { return OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(); }
    }

    /// <summary>Copies packaged bridge assets into the private install location, verifies under lock and rolls back failures.</summary>
    public static VoxMcpClientSetup InstallAndVerify(string modSourcePath, bool isZip)
    {
        if (!IsSupported) return Failure("install_failed");
        if (!TryReadAssets(modSourcePath, isZip, out Dictionary<string, byte[]> assets, out string readError))
            return Failure(readError);

        string directory;
        try
        {
            directory = InstalledDirectory;
            VoxMcpPrivateStorage.EnsurePrivateDirectory(directory);
        }
        catch (Exception)
        {
            return Failure("install_failed");
        }

        try
        {
            using (AcquireSetupLock(directory))
            {
                var state = new InstallState();
                try
                {
                    ApplyAssets(directory, assets, state);
                }
                catch (Exception)
                {
                    RollbackAssets(directory, state);
                    return Failure("install_failed");
                }

                VoxMcpClientSetup result;
                try
                {
                    result = VerifyInstalled();
                }
                catch (Exception)
                {
                    RollbackAssets(directory, state);
                    return Failure("install_failed");
                }
                if (!result.Ready)
                {
                    RollbackAssets(directory, state);
                    return result;
                }
                CommitBackups(state);
                return result;
            }
        }
        catch (Exception)
        {
            return Failure("install_failed");
        }
    }

    /// <summary>Verifies installed file integrity, privacy and the bridge self-check without modifying files.</summary>
    public static VoxMcpClientSetup VerifyInstalled()
    {
        if (!IsSupported) return Failure("install_failed");
        string directory;
        try { directory = InstalledDirectory; }
        catch (Exception) { return Failure("install_failed"); }

        try
        {
            if (!Directory.Exists(directory)) return Failure("asset_missing");
            VoxMcpPrivateStorage.RequirePrivateDirectory(directory);
            foreach (AssetSpec spec in Assets)
            {
                string path = Path.Combine(directory, spec.Name);
                var info = new FileInfo(path);
                if (!info.Exists) return Failure("asset_missing");
                VoxMcpPrivateStorage.RequirePrivateFile(path);
                if (info.Length <= 0 || info.Length > spec.MaxBytes) return Failure("asset_invalid");
                byte[] bytes = ReadInstalledFile(path, spec.MaxBytes);
                if (bytes == null || !ValidateAsset(spec, bytes)) return Failure("asset_invalid");
            }
        }
        catch (IOException) { return Failure("asset_invalid"); }
        catch (UnauthorizedAccessException) { return Failure("asset_invalid"); }
        catch (NotSupportedException) { return Failure("asset_invalid"); }

        string selfCheckError = RunSelfCheck(directory);
        if (selfCheckError != null) return Failure(selfCheckError);

        string bridgePath = Path.Combine(directory, DllName);
        return new VoxMcpClientSetup
        {
            Ready = true,
            Error = null,
            BridgePath = bridgePath,
            Command = "dotnet",
            Args = new[] { bridgePath },
            ConfigJson = BuildConfigJson(bridgePath)
        };
    }

    static VoxMcpClientSetup Failure(string error)
    {
        return new VoxMcpClientSetup { Ready = false, Error = error };
    }

    static string ResolveRoot()
    {
        string home = Environment.GetEnvironmentVariable(VoxMcpDiscovery.HomeEnv);
        if (!string.IsNullOrWhiteSpace(home)) return Path.GetFullPath(home);

        if (OperatingSystem.IsWindows())
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local))
                local = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(local)) throw new InvalidOperationException("Per-user data directory is unavailable.");
            return Path.Combine(local, "AutoChisel", "mcp");
        }
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(data) && Path.IsPathRooted(data))
                return Path.Combine(Path.GetFullPath(data), "autochisel", "mcp");
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(profile)) throw new InvalidOperationException("Per-user data directory is unavailable.");
            return Path.Combine(profile, ".local", "share", "autochisel", "mcp");
        }
        throw new PlatformNotSupportedException("Bridge setup is not supported on this platform.");
    }

    static bool TryReadAssets(string modSourcePath, bool isZip, out Dictionary<string, byte[]> assets, out string error)
    {
        assets = null;
        error = null;
        if (string.IsNullOrWhiteSpace(modSourcePath))
        {
            error = "source_unavailable";
            return false;
        }

        string sourcePath;
        try { sourcePath = Path.GetFullPath(modSourcePath); }
        catch (Exception) { error = "source_unavailable"; return false; }

        var loaded = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (isZip)
        {
            try
            {
                var zipInfo = new FileInfo(sourcePath);
                if (!zipInfo.Exists || (zipInfo.Attributes & FileAttributes.ReparsePoint) != 0 || zipInfo.LinkTarget != null)
                {
                    error = "source_unavailable";
                    return false;
                }
                using (ZipArchive archive = ZipFile.OpenRead(sourcePath))
                {
                    foreach (AssetSpec spec in Assets)
                    {
                        ZipArchiveEntry entry = null;
                        string entryPath = AssetPrefix + spec.Name;
                        foreach (ZipArchiveEntry candidate in archive.Entries)
                        {
                            if (!string.Equals(candidate.FullName, entryPath, StringComparison.Ordinal)) continue;
                            if (entry != null)
                            {
                                error = "asset_invalid";
                                return false;
                            }
                            entry = candidate;
                        }
                        if (entry == null)
                        {
                            error = "asset_missing";
                            return false;
                        }
                        if (entry.Length <= 0 || entry.Length > spec.MaxBytes)
                        {
                            error = "asset_invalid";
                            return false;
                        }
                        byte[] bytes;
                        try
                        {
                            using (Stream stream = entry.Open())
                                bytes = ReadBounded(stream, spec.MaxBytes);
                        }
                        catch (InvalidDataException) { error = "asset_invalid"; return false; }
                        if (bytes == null || bytes.Length == 0 || !ValidateAsset(spec, bytes))
                        {
                            error = "asset_invalid";
                            return false;
                        }
                        loaded[spec.Name] = bytes;
                    }
                }
            }
            catch (IOException) { error = "source_unavailable"; return false; }
            catch (InvalidDataException) { error = "source_unavailable"; return false; }
            catch (UnauthorizedAccessException) { error = "source_unavailable"; return false; }
            catch (NotSupportedException) { error = "source_unavailable"; return false; }
        }
        else
        {
            if (!Directory.Exists(sourcePath))
            {
                error = "source_unavailable";
                return false;
            }
            string assetDirectory = Path.Combine(sourcePath, "assets", "chiselreborn", "mcp", "bridge", "v1");
            foreach (AssetSpec spec in Assets)
            {
                string path = Path.Combine(assetDirectory, spec.Name);
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    error = "asset_missing";
                    return false;
                }
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null
                    || info.Length <= 0 || info.Length > spec.MaxBytes)
                {
                    error = "asset_invalid";
                    return false;
                }
                byte[] bytes;
                try
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.SequentialScan))
                        bytes = ReadBounded(stream, spec.MaxBytes);
                }
                catch (IOException) { error = "source_unavailable"; return false; }
                catch (UnauthorizedAccessException) { error = "source_unavailable"; return false; }
                if (bytes == null || bytes.Length == 0 || !ValidateAsset(spec, bytes))
                {
                    error = "asset_invalid";
                    return false;
                }
                loaded[spec.Name] = bytes;
            }
        }

        assets = loaded;
        return true;
    }

    static byte[] ReadBounded(Stream stream, int maxBytes)
    {
        using (var memory = new MemoryStream())
        {
            var buffer = new byte[8192];
            while (true)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                if (memory.Length + read > maxBytes) return null;
                memory.Write(buffer, 0, read);
            }
            return memory.ToArray();
        }
    }

    static byte[] ReadInstalledFile(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null) return null;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.SequentialScan))
            return ReadBounded(stream, maxBytes);
    }

    static bool ValidateAsset(AssetSpec spec, byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0 || bytes.Length > spec.MaxBytes) return false;
        if (spec.RequireDll)
            return bytes.Length >= 2 && bytes[0] == (byte)'M' && bytes[1] == (byte)'Z';

        try
        {
            using (JsonDocument document = JsonDocument.Parse(bytes))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
                if (spec.RequireRuntimeConfig)
                {
                    if (!document.RootElement.TryGetProperty("runtimeOptions", out JsonElement options)
                        || options.ValueKind != JsonValueKind.Object)
                        return false;
                }
                return true;
            }
        }
        catch (JsonException) { return false; }
    }

    static void ApplyAssets(string directory, Dictionary<string, byte[]> assets, InstallState state)
    {
        var changed = new List<AssetSpec>();
        foreach (AssetSpec spec in Assets)
        {
            string target = Path.Combine(directory, spec.Name);
            if (Directory.Exists(target)) throw new IOException("Install path is a directory.");
            var info = new FileInfo(target);
            bool exists = info.Exists;
            if (exists && ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null))
                throw new IOException("Installed bridge file is a reparse point.");
            byte[] wanted = assets[spec.Name];
            if (exists)
            {
                VoxMcpPrivateStorage.ProtectFile(target);
                byte[] current;
                using (var stream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, FileOptions.SequentialScan))
                    current = ReadBounded(stream, spec.MaxBytes);
                if (current == null) throw new IOException("Installed bridge file is too large.");
                if (BytesEqual(current, wanted)) continue;
            }
            changed.Add(spec);
        }
        if (changed.Count == 0) return;

        string nonce = Guid.NewGuid().ToString("N");
        try
        {
            foreach (AssetSpec spec in changed)
            {
                string temp = Path.Combine(directory, "." + spec.Name + "." + nonce + ".tmp");
                state.Temps[spec.Name] = temp;
                WriteNewPrivateFile(temp, assets[spec.Name]);
            }
            foreach (AssetSpec spec in changed)
            {
                string target = Path.Combine(directory, spec.Name);
                if (File.Exists(target))
                {
                    string backup = Path.Combine(directory, "." + spec.Name + "." + nonce + ".bak");
                    File.Move(target, backup);
                    state.Backups[spec.Name] = backup;
                }
            }
            foreach (AssetSpec spec in changed)
            {
                string target = Path.Combine(directory, spec.Name);
                string temp = state.Temps[spec.Name];
                File.Move(temp, target);
                state.Temps.Remove(spec.Name);
                state.Moved.Add(spec.Name);
            }
        }
        finally
        {
            foreach (string temp in state.Temps.Values)
            {
                try { File.Delete(temp); } catch (Exception) { }
            }
            state.Temps.Clear();
        }
    }

    static void RollbackAssets(string directory, InstallState state)
    {
        foreach (string name in state.Moved)
        {
            if (state.Backups.ContainsKey(name)) continue;
            try { File.Delete(Path.Combine(directory, name)); } catch (Exception) { }
        }
        foreach (string name in new List<string>(state.Backups.Keys))
        {
            try
            {
                File.Move(state.Backups[name], Path.Combine(directory, name), overwrite: true);
                state.Backups.Remove(name);
            }
            catch (Exception) { }
        }
        state.Moved.Clear();
    }

    static void CommitBackups(InstallState state)
    {
        foreach (string name in new List<string>(state.Backups.Keys))
        {
            try
            {
                File.Delete(state.Backups[name]);
                state.Backups.Remove(name);
            }
            catch (Exception) { }
        }
        state.Moved.Clear();
    }

    static bool BytesEqual(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    static void WriteNewPrivateFile(string path, byte[] bytes)
    {
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }
        VoxMcpPrivateStorage.ProtectFile(path);
    }

    static FileStream AcquireSetupLock(string directory)
    {
        string lockPath = Path.Combine(directory, ".setup.lock");
        var info = new FileInfo(lockPath);
        if (info.Exists && ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null))
            throw new IOException("Setup lock is a reparse point.");
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(SetupLockTimeoutMs);
        while (true)
        {
            FileStream stream = null;
            try
            {
                stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (IOException)
            {
                if (DateTime.UtcNow >= deadline) throw new IOException("Setup is already running.");
                Thread.Sleep(20);
                continue;
            }
            try
            {
                VoxMcpPrivateStorage.ProtectFile(lockPath);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
    }

    static string RunSelfCheck(string directory)
    {
        try
        {
            return Task.Run(() => RunSelfCheckAsync(directory)).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return "self_check_failed";
        }
    }

    static async Task<string> RunSelfCheckAsync(string directory)
    {
        string bridgePath = Path.Combine(directory, DllName);
        var info = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add(bridgePath);
        info.ArgumentList.Add("--self-check");
        info.Environment.Remove("DOTNET_STARTUP_HOOKS");
        info.Environment.Remove("DOTNET_ADDITIONAL_DEPS");

        Process process;
        try
        {
            process = Process.Start(info);
        }
        catch (Win32Exception)
        {
            return "dotnet_missing";
        }
        catch (Exception)
        {
            return "self_check_failed";
        }
        if (process == null) return "self_check_failed";

        using (process)
        using (var cts = new CancellationTokenSource(SelfCheckTimeoutMs))
        {
            Task<(string Text, bool TooLong)> stdoutTask = ReadBoundedTextAsync(process.StandardOutput, 32 * 1024, cts.Token);
            Task<(string Text, bool TooLong)> stderrTask = ReadBoundedTextAsync(process.StandardError, 4 * 1024, cts.Token);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                (string Text, bool TooLong) stdout = await stdoutTask.WaitAsync(cts.Token).ConfigureAwait(false);
                await stderrTask.WaitAsync(cts.Token).ConfigureAwait(false);
                if (process.ExitCode != 0 || stdout.TooLong || !ValidateSelfCheckOutput(stdout.Text))
                    return "self_check_failed";
                return null;
            }
            catch (OperationCanceledException)
            {
                KillProcess(process);
                return "self_check_failed";
            }
            catch (Exception)
            {
                KillProcess(process);
                return "self_check_failed";
            }
        }
    }

    static async Task<(string Text, bool TooLong)> ReadBoundedTextAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var builder = new StringBuilder();
        var buffer = new char[1024];
        bool tooLong = false;
        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0) break;
            if (tooLong) continue;
            if (builder.Length + read > maxChars)
            {
                tooLong = true;
                builder.Clear();
                continue;
            }
            builder.Append(buffer, 0, read);
        }
        return (tooLong ? null : builder.ToString(), tooLong);
    }

    static void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception) { }
    }

    static bool ValidateSelfCheckOutput(string text)
    {
        if (text == null) return false;
        string single = null;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (single != null) return false;
            single = line;
        }
        if (single == null) return false;
        try
        {
            using (JsonDocument document = JsonDocument.Parse(single))
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;
                return root.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.True
                    && root.TryGetProperty("layoutVersion", out JsonElement layout) && layout.ValueKind == JsonValueKind.Number
                    && layout.TryGetInt32(out int layoutValue) && layoutValue == LayoutVersion
                    && root.TryGetProperty("serverName", out JsonElement name) && name.ValueKind == JsonValueKind.String
                    && name.GetString() == VoxMcpContract.ServerName
                    && root.TryGetProperty("serverVersion", out JsonElement version) && version.ValueKind == JsonValueKind.String
                    && version.GetString() == VoxMcpContract.ServerVersion
                    && root.TryGetProperty("protocolVersion", out JsonElement protocol) && protocol.ValueKind == JsonValueKind.String
                    && protocol.GetString() == VoxMcpContract.DefaultLegacyProtocolVersion
                    && root.TryGetProperty("toolCount", out JsonElement toolCount) && toolCount.ValueKind == JsonValueKind.Number
                    && toolCount.TryGetInt32(out int tools) && tools == 7
                    && root.TryGetProperty("offlineStatus", out JsonElement offline) && offline.ValueKind == JsonValueKind.True;
            }
        }
        catch (JsonException) { return false; }
    }

    static string BuildConfigJson(string bridgePath)
    {
        var config = new Dictionary<string, object>
        {
            ["mcpServers"] = new Dictionary<string, object>
            {
                ["autochisel"] = new Dictionary<string, object>
                {
                    ["command"] = "dotnet",
                    ["args"] = new[] { bridgePath }
                }
            }
        };
        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }
}
