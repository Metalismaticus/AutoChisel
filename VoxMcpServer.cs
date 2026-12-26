using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AutomaticChiselling;

/// <summary>Immutable snapshot of a validated DSL model waiting for player acceptance.</summary>
public sealed class VoxMcpPendingPush
{
    public string PushId { get; }
    public string RequestId { get; }
    public string Name { get; }
    public string Dsl { get; }
    public PromptStats Stats { get; }
    public DateTime QueuedUtc { get; }
    public DateTime ExpiresUtc { get; }

    internal VoxMcpPendingPush(string pushId, string requestId, string name, string dsl, PromptStats stats,
        DateTime queuedUtc, DateTime expiresUtc)
    {
        PushId = pushId;
        RequestId = requestId;
        Name = name;
        Dsl = dsl;
        Stats = stats;
        QueuedUtc = queuedUtc;
        ExpiresUtc = expiresUtc;
    }
}

internal sealed class VoxMcpServer : IDisposable
{
    internal const string ServerName = VoxMcpContract.ServerName;
    internal const string ServerVersion = VoxMcpContract.ServerVersion;
    internal const string ModernProtocolVersion = VoxMcpContract.ModernProtocolVersion;
    internal const string DefaultLegacyProtocolVersion = VoxMcpContract.DefaultLegacyProtocolVersion;
    internal const int MaxDslChars = VoxMcpContract.MaxDslChars;

    internal static readonly string[] LegacyProtocolVersions = VoxMcpContract.LegacyProtocolVersions;
    internal static readonly string[] SupportedProtocolVersions = VoxMcpContract.SupportedProtocolVersions;

    const int MaxPromptChars = 16 * 1024;
    const int MaxConnections = 16;
    const int IoTimeoutMs = 10_000;
    const int BusyResponseTimeoutMs = 2_000;
    const int BusyDrainMs = 25;
    const string AuthRealm = "Bearer realm=\"autochisel-vox\"";

    readonly object _gate = new();
    readonly string _token;
    readonly string _sessionId = Guid.NewGuid().ToString("N");
    readonly ConcurrentDictionary<Socket, byte> _clients = new();
    readonly SemaphoreSlim _connectionLimits = new SemaphoreSlim(MaxConnections, MaxConnections);

    TcpListener _listener;
    CancellationTokenSource _cts;
    Task _acceptLoop;
    string _url;
    int _port;
    bool _started;
    bool _disposed;
    bool _discoveryWritten;
    long _requestSeq;
    PendingRequest _pending;

    long _pushSeq;
    long _modelSeq;
    int _allowModelRead;
    readonly List<VoxMcpPendingPush> _pendingPushes = new List<VoxMcpPendingPush>();
    readonly HashSet<string> _seenPushRequests = new HashSet<string>(StringComparer.Ordinal);
    readonly Queue<string> _seenPushOrder = new Queue<string>();
    CurrentModel _currentModel;
    string _generatorTask;

    sealed class PendingRequest
    {
        public readonly string Id;
        public readonly string Prompt;
        public readonly TaskCompletionSource<string> Tcs =
            new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        public PendingRequest(string id, string prompt)
        {
            Id = id;
            Prompt = prompt;
        }
    }

    sealed class CurrentModel
    {
        public readonly string Revision;
        public readonly string Name;
        public readonly string Dsl;
        public readonly PromptStats Stats;

        public CurrentModel(string revision, string name, string dsl, PromptStats stats)
        {
            Revision = revision;
            Name = name;
            Dsl = dsl;
            Stats = stats;
        }
    }

    public VoxMcpServer()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        _token = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public string Token
    {
        get { return _token; }
    }

    /// <summary>Explicit player opt-in. Denied by default; gates only get_current_model.</summary>
    public bool AllowModelRead
    {
        get { return Volatile.Read(ref _allowModelRead) != 0; }
        set { Volatile.Write(ref _allowModelRead, value ? 1 : 0); }
    }

    /// <summary>Raised outside locks when pending model pushes change; a UI refresh hint only.</summary>
    public event Action ModelPushesChanged;

    public string Start()
    {
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VoxMcpServer));
            if (_started) return _url;

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(64);
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            string url = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/mcp";
            var cts = new CancellationTokenSource();
            var record = new VoxMcpDiscoveryRecord
            {
                Version = 1,
                Url = url,
                Token = _token,
                SessionId = _sessionId,
                Pid = Environment.ProcessId,
                StartedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            };
            try
            {
                VoxMcpDiscovery.Write(record);
            }
            catch
            {
                try { listener.Stop(); } catch (Exception) { }
                try { cts.Dispose(); } catch (Exception) { }
                throw;
            }

            _listener = listener;
            _cts = cts;
            _port = port;
            _url = url;
            _discoveryWritten = true;
            _started = true;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
            return _url;
        }
    }

    public Task<string> RequestAsync(string prompt, CancellationToken ct)
    {
        if (prompt == null) throw new ArgumentNullException(nameof(prompt));
        if (prompt.Length > MaxPromptChars)
            throw new ArgumentOutOfRangeException(nameof(prompt), "Prompt exceeds bounds.");

        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VoxMcpServer));
            if (!_started) throw new InvalidOperationException("Start() must be called before RequestAsync().");
            _generatorTask = null;
        }

        return RequestCoreAsync(prompt, ct);
    }

    /// <summary>
    /// Publishes the latest explicit player generator request for get_generator_kit.
    /// Returns false when the server is offline/disposed or the prompt is invalid. Supersedes any
    /// pending DSL task so a stale VOX task cannot answer the generator request.
    /// </summary>
    public bool TryPublishGeneratorTask(string prompt)
    {
        string normalized = prompt == null ? null : prompt.Trim();
        if (!IsValidGeneratorTaskPrompt(normalized)) return false;
        lock (_gate)
        {
            if (_disposed || !_started) return false;
            _generatorTask = normalized;
            PendingRequest previous = _pending;
            _pending = null;
            previous?.Tcs.TrySetCanceled();
            return true;
        }
    }

    static bool IsValidGeneratorTaskPrompt(string prompt)
    {
        if (string.IsNullOrEmpty(prompt) || prompt.Length > MaxPromptChars) return false;
        for (int i = 0; i < prompt.Length; i++)
        {
            char c = prompt[i];
            if (c == 0x7F || (c < 0x20 && c != '\n' && c != '\r' && c != '\t')) return false;
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= prompt.Length || !char.IsLowSurrogate(prompt[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }
        return true;
    }

    async Task<string> RequestCoreAsync(string prompt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        string id = "req-" + _sessionId + "-"
            + Interlocked.Increment(ref _requestSeq).ToString(CultureInfo.InvariantCulture);
        PendingRequest pending;

        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(VoxMcpServer));
            PendingRequest previous = _pending;
            pending = new PendingRequest(id, prompt);
            _pending = pending;
            previous?.Tcs.TrySetCanceled();
        }

        using (ct.Register(() => CancelPending(id, ct)))
        {
            try
            {
                return await pending.Tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    if (_pending != null && string.Equals(_pending.Id, id, StringComparison.Ordinal))
                        _pending = null;
                }
            }
        }
    }

    void CancelPending(string id, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_pending != null && string.Equals(_pending.Id, id, StringComparison.Ordinal))
            {
                PendingRequest pending = _pending;
                _pending = null;
                pending.Tcs.TrySetCanceled(ct);
            }
        }
    }

    internal bool TryGetCurrentTask(out string requestId, out string prompt)
    {
        lock (_gate)
        {
            if (_pending != null)
            {
                requestId = _pending.Id;
                prompt = _pending.Prompt;
                return true;
            }
        }
        requestId = null;
        prompt = null;
        return false;
    }

    internal bool TryCompleteTask(string requestId, string dsl)
    {
        lock (_gate)
        {
            if (_disposed || _pending == null
                || !string.Equals(_pending.Id, requestId, StringComparison.Ordinal))
                return false;

            PendingRequest pending = _pending;
            _pending = null;
            pending.Tcs.TrySetResult(dsl);
            return true;
        }
    }

    static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    static bool HasControlChars(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < 0x20 || c == 0x7F) return true;
        }
        return false;
    }

    static bool IsValidRequestId(string requestId)
    {
        return !string.IsNullOrEmpty(requestId)
            && requestId.Length <= VoxMcpContract.MaxRequestIdChars
            && !HasControlChars(requestId);
    }

    static bool IsValidName(string name)
    {
        return name != null
            && name.Length <= VoxMcpContract.MaxNameChars
            && !HasControlChars(name);
    }

    static VoxMcpToolResult ToolError(string error)
    {
        return new VoxMcpToolResult
        {
            IsError = true,
            Json = JsonSerializer.Serialize(new { error }, JsonOptions)
        };
    }

    /// <summary>Stores a validated current-model snapshot for model reads and statistics.</summary>
    public bool PublishCurrentModel(string name, string dsl)
    {
        if (string.IsNullOrEmpty(dsl))
        {
            lock (_gate)
            {
                if (_disposed) return false;
                _currentModel = null;
                return true;
            }
        }
        if (dsl.Length > MaxDslChars) return false;
        string normalizedName = name ?? string.Empty;
        if (!IsValidName(normalizedName)) return false;

        PromptBuildResult build;
        try
        {
            build = PromptShapeGenerator.Build(dsl);
        }
        catch (Exception)
        {
            return false;
        }
        if (build == null || !build.Ok) return false;

        lock (_gate)
        {
            if (_disposed) return false;
            _currentModel = new CurrentModel("model-" + (++_modelSeq).ToString(CultureInfo.InvariantCulture),
                normalizedName, dsl, build.Stats ?? new PromptStats());
            return true;
        }
    }

    /// <summary>Returns copies of pending pushes, oldest first; expired entries are dropped.</summary>
    public IReadOnlyList<VoxMcpPendingPush> GetPendingModelPushes()
    {
        bool expired = false;
        VoxMcpPendingPush[] snapshot;
        lock (_gate)
        {
            expired = ExpireLocked(DateTime.UtcNow);
            snapshot = _pendingPushes.ToArray();
        }
        if (expired) RaiseModelPushesChanged();
        return snapshot;
    }

    /// <summary>Consumes one pending push for explicit player acceptance. Never applies it or changes the world.</summary>
    public bool TryAcceptModelPush(string pushId, out VoxMcpPendingPush push)
    {
        push = null;
        if (string.IsNullOrEmpty(pushId)) return false;
        bool changed = false;
        lock (_gate)
        {
            if (_disposed) return false;
            changed = ExpireLocked(DateTime.UtcNow);
            for (int i = 0; i < _pendingPushes.Count; i++)
            {
                if (string.Equals(_pendingPushes[i].PushId, pushId, StringComparison.Ordinal))
                {
                    push = _pendingPushes[i];
                    _pendingPushes.RemoveAt(i);
                    changed = true;
                    break;
                }
            }
        }
        if (changed) RaiseModelPushesChanged();
        return push != null;
    }

    /// <summary>Rejects and removes one pending push. Rejected/expired ids cannot be accepted later.</summary>
    public bool TryRejectModelPush(string pushId)
    {
        if (string.IsNullOrEmpty(pushId)) return false;
        bool removed = false;
        bool changed = false;
        lock (_gate)
        {
            changed = ExpireLocked(DateTime.UtcNow);
            if (!_disposed)
            {
                for (int i = 0; i < _pendingPushes.Count; i++)
                {
                    if (string.Equals(_pendingPushes[i].PushId, pushId, StringComparison.Ordinal))
                    {
                        _pendingPushes.RemoveAt(i);
                        removed = true;
                        changed = true;
                        break;
                    }
                }
            }
        }
        if (changed) RaiseModelPushesChanged();
        return removed;
    }

    internal int ExpireModelPushes(DateTime utcNow)
    {
        int removed = 0;
        lock (_gate)
        {
            int before = _pendingPushes.Count;
            ExpireLocked(utcNow);
            removed = before - _pendingPushes.Count;
        }
        if (removed > 0) RaiseModelPushesChanged();
        return removed;
    }

    bool ExpireLocked(DateTime utcNow)
    {
        bool changed = false;
        for (int i = _pendingPushes.Count - 1; i >= 0; i--)
        {
            if (_pendingPushes[i].ExpiresUtc <= utcNow)
            {
                _pendingPushes.RemoveAt(i);
                changed = true;
            }
        }
        return changed;
    }

    void RaiseModelPushesChanged()
    {
        try { ModelPushesChanged?.Invoke(); }
        catch (Exception) { }
    }

    void RememberPushRequestLocked(string requestId)
    {
        _seenPushRequests.Add(requestId);
        _seenPushOrder.Enqueue(requestId);
        while (_seenPushOrder.Count > VoxMcpContract.ReplayCapacity)
            _seenPushRequests.Remove(_seenPushOrder.Dequeue());
    }

    VoxMcpPendingPush FindPendingByRequestIdLocked(string requestId)
    {
        for (int i = 0; i < _pendingPushes.Count; i++)
        {
            if (string.Equals(_pendingPushes[i].RequestId, requestId, StringComparison.Ordinal))
                return _pendingPushes[i];
        }
        return null;
    }

    internal VoxMcpToolResult PushModel(string requestId, string dsl, string name)
    {
        if (!IsValidRequestId(requestId) || dsl == null || dsl.Length > MaxDslChars
            || (name != null && !IsValidName(name)))
            return ToolError("invalid_arguments");

        lock (_gate)
        {
            if (_disposed) return ToolError("game_offline");
            if (_seenPushRequests.Contains(requestId) || FindPendingByRequestIdLocked(requestId) != null)
                return ToolError("duplicate_request_id");
        }

        PromptBuildResult build;
        try
        {
            build = PromptShapeGenerator.Build(dsl);
        }
        catch (Exception)
        {
            return ToolError("invalid_dsl");
        }
        if (build == null || !build.Ok || build.Shape == null)
        {
            return new VoxMcpToolResult
            {
                IsError = true,
                Json = JsonSerializer.Serialize(new
                {
                    error = "invalid_dsl",
                    errors = IssuesJson(build?.Errors),
                    warnings = IssuesJson(build?.Warnings)
                }, JsonOptions)
            };
        }

        VoxMcpPendingPush push;
        bool expired = false;
        VoxMcpToolResult result;
        lock (_gate)
        {
            if (_disposed) return ToolError("game_offline");
            expired = ExpireLocked(DateTime.UtcNow);
            if (_seenPushRequests.Contains(requestId) || FindPendingByRequestIdLocked(requestId) != null)
            {
                result = ToolError("duplicate_request_id");
            }
            else if (_pendingPushes.Count >= VoxMcpContract.MaxPendingPushes)
            {
                result = new VoxMcpToolResult
                {
                    IsError = true,
                    Json = JsonSerializer.Serialize(new { error = "queue_full", capacity = VoxMcpContract.MaxPendingPushes }, JsonOptions)
                };
            }
            else
            {
                DateTime now = DateTime.UtcNow;
                push = new VoxMcpPendingPush(
                    "push-" + _sessionId + "-" + (++_pushSeq).ToString(CultureInfo.InvariantCulture),
                    requestId,
                    name ?? string.Empty,
                    dsl,
                    build.Stats ?? new PromptStats(),
                    now,
                    now.AddSeconds(VoxMcpContract.PushTtlSeconds));
                _pendingPushes.Add(push);
                RememberPushRequestLocked(requestId);
                result = new VoxMcpToolResult
                {
                    IsError = false,
                    Json = JsonSerializer.Serialize(new
                    {
                        status = "pending_player_acceptance",
                        queued = true,
                        pushId = push.PushId,
                        requestId = push.RequestId,
                        name = push.Name,
                        stats = StatsJson(push.Stats)
                    }, JsonOptions)
                };
            }
        }
        if (expired || !result.IsError) RaiseModelPushesChanged();
        return result;
    }

    internal string GetStatusJson()
    {
        bool pendingTask;
        int pendingPushes;
        bool modelAvailable;
        string modelRevision;
        bool allowModelRead;
        bool expired;
        lock (_gate)
        {
            expired = ExpireLocked(DateTime.UtcNow);
            pendingTask = _pending != null;
            pendingPushes = _pendingPushes.Count;
            modelAvailable = _currentModel != null;
            modelRevision = _currentModel?.Revision;
            allowModelRead = Volatile.Read(ref _allowModelRead) != 0;
        }
        if (expired) RaiseModelPushesChanged();
        return JsonSerializer.Serialize(new
        {
            connected = true,
            game = "online",
            serverName = ServerName,
            serverVersion = ServerVersion,
            pendingTask,
            pendingPushes,
            pendingPushCapacity = VoxMcpContract.MaxPendingPushes,
            modelAvailable,
            modelRevision,
            allowModelRead
        }, JsonOptions);
    }

    internal VoxMcpToolResult GetCurrentModel()
    {
        bool allow;
        CurrentModel model;
        bool expired;
        lock (_gate)
        {
            expired = ExpireLocked(DateTime.UtcNow);
            allow = Volatile.Read(ref _allowModelRead) != 0;
            model = _currentModel;
        }
        if (expired) RaiseModelPushesChanged();
        if (!allow) return ToolError("permission_denied");
        if (model == null)
        {
            return new VoxMcpToolResult
            {
                IsError = false,
                Json = JsonSerializer.Serialize(new
                {
                    available = false,
                    revision = (string)null,
                    name = (string)null,
                    dsl = (string)null,
                    stats = (object)null
                }, JsonOptions)
            };
        }
        return new VoxMcpToolResult
        {
            IsError = false,
            Json = JsonSerializer.Serialize(new
            {
                available = true,
                revision = model.Revision,
                name = model.Name,
                dsl = model.Dsl,
                stats = StatsJson(model.Stats)
            }, JsonOptions)
        };
    }

    internal VoxMcpToolResult GetModelStats()
    {
        CurrentModel model;
        bool expired;
        lock (_gate)
        {
            expired = ExpireLocked(DateTime.UtcNow);
            model = _currentModel;
        }
        if (expired) RaiseModelPushesChanged();
        if (model == null)
        {
            return new VoxMcpToolResult
            {
                IsError = false,
                Json = JsonSerializer.Serialize(new
                {
                    available = false,
                    revision = (string)null,
                    name = (string)null,
                    stats = (object)null
                }, JsonOptions)
            };
        }
        return new VoxMcpToolResult
        {
            IsError = false,
            Json = JsonSerializer.Serialize(new
            {
                available = true,
                revision = model.Revision,
                name = model.Name,
                stats = StatsJson(model.Stats)
            }, JsonOptions)
        };
    }

    internal VoxMcpToolResult GetGeneratorKit()
    {
        string generatorTask;
        lock (_gate)
        {
            generatorTask = _disposed ? null : _generatorTask;
        }
        return new VoxMcpToolResult { IsError = false, Json = VoxMcpGeneratorKit.JsonWithGeneratorTask(generatorTask) };
    }

    static object[] IssuesJson(List<PromptIssue> issues)
    {
        if (issues == null || issues.Count == 0) return Array.Empty<object>();
        int count = Math.Min(issues.Count, VoxMcpContract.MaxReportedIssues);
        var result = new object[count];
        for (int i = 0; i < count; i++)
            result[i] = new { line = issues[i].Line, message = issues[i].Message };
        return result;
    }

    static object StatsJson(PromptStats stats)
    {
        stats = stats ?? new PromptStats();
        var colors = new List<object>();
        if (stats.ColorUsage != null)
        {
            for (int i = 0; i < stats.ColorUsage.Count; i++)
            {
                PromptColorUsage color = stats.ColorUsage[i];
                if (color == null) continue;
                colors.Add(new
                {
                    name = color.Name ?? string.Empty,
                    r = (int)color.R,
                    g = (int)color.G,
                    b = (int)color.B,
                    voxels = color.Voxels
                });
            }
        }
        return new
        {
            sizeX = stats.SizeX,
            sizeY = stats.SizeY,
            sizeZ = stats.SizeZ,
            filledVoxels = stats.FilledVoxels,
            hasBounds = stats.HasBounds,
            minX = stats.MinX,
            minY = stats.MinY,
            minZ = stats.MinZ,
            maxX = stats.MaxX,
            maxY = stats.MaxY,
            maxZ = stats.MaxZ,
            declaredColors = stats.DeclaredColors,
            usedColors = stats.UsedColors,
            commands = stats.Commands,
            addCommands = stats.AddCommands,
            subtractCommands = stats.SubtractCommands,
            mirrorCommands = stats.MirrorCommands,
            work = stats.Work,
            workLimit = stats.WorkLimit,
            exposedFaces = stats.ExposedFaces,
            colorUsage = colors.ToArray()
        };
    }

    public void Dispose()
    {
        TcpListener listener;
        CancellationTokenSource cts;
        Task acceptLoop;
        bool deleteDiscovery;

        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            PendingRequest pending = _pending;
            _pending = null;
            pending?.Tcs.TrySetCanceled();
            listener = _listener;
            _listener = null;
            cts = _cts;
            _cts = null;
            acceptLoop = _acceptLoop;
            _acceptLoop = null;
            deleteDiscovery = _discoveryWritten;
            _discoveryWritten = false;
            _pendingPushes.Clear();
            _seenPushRequests.Clear();
            _seenPushOrder.Clear();
            _currentModel = null;
            _generatorTask = null;
            _allowModelRead = 0;
        }

        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        try { listener?.Stop(); } catch (SocketException) { }
        foreach (Socket client in _clients.Keys)
        {
            try { client.Dispose(); } catch (ObjectDisposedException) { }
        }
        try { acceptLoop?.Wait(1000); } catch (AggregateException) { }
        cts?.Dispose();
        if (deleteDiscovery)
        {
            try { VoxMcpDiscovery.DeleteIfOwned(_sessionId, _token); }
            catch (Exception) { }
        }
    }

    async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            if (ct.IsCancellationRequested)
            {
                try { socket.Dispose(); } catch (ObjectDisposedException) { }
                break;
            }

            bool slot;
            lock (_gate)
            {
                if (_disposed)
                {
                    try { socket.Dispose(); } catch (ObjectDisposedException) { }
                    break;
                }
                _clients[socket] = 0;
                slot = _connectionLimits.Wait(0);
            }
            if (!slot)
            {
                await RejectBusyAsync(socket, ct).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleConnectionAsync(socket, ct));
        }
    }

    async Task RejectBusyAsync(Socket socket, CancellationToken serverToken)
    {
        try
        {
            using (var stream = new NetworkStream(socket, ownsSocket: false))
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
            {
                timeout.CancelAfter(BusyResponseTimeoutMs);
                await SendJsonErrorAsync(stream, 503, -32603, "Server busy", timeout.Token, null).ConfigureAwait(false);
                try { socket.Shutdown(SocketShutdown.Send); } catch (Exception) { }
                using (var drain = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
                {
                    drain.CancelAfter(BusyDrainMs);
                    var buffer = new byte[1024];
                    try
                    {
                        int drained = 0;
                        while (drained < 4096)
                        {
                            int read = await stream.ReadAsync(buffer.AsMemory(), drain.Token).ConfigureAwait(false);
                            if (read <= 0) break;
                            drained += read;
                        }
                    }
                    catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
        finally
        {
            _clients.TryRemove(socket, out _);
            try { socket.Dispose(); } catch (Exception) { }
        }
    }

    async Task HandleConnectionAsync(Socket socket, CancellationToken serverToken)
    {
        try
        {
            if (!(socket.RemoteEndPoint is IPEndPoint remote) || !IPAddress.IsLoopback(remote.Address))
                return;

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
            {
                timeout.CancelAfter(IoTimeoutMs);
                var stream = new NetworkStream(socket, ownsSocket: false);

                VoxMcpHttpRequest request;
                try
                {
                    request = await VoxMcpHttp.ReadAsync(stream, timeout.Token, ValidateRequestHead).ConfigureAwait(false);
                }
                catch (VoxMcpHttpException ex)
                {
                    await SendJsonErrorAsync(stream, ex.Status, VoxMcpProtocol.ErrorCodeForStatus(ex.Status), ex.Message, timeout.Token, ex.ExtraHeader).ConfigureAwait(false);
                    return;
                }

                VoxMcpOutcome outcome;
                try
                {
                    outcome = VoxMcpProtocol.Handle(request.Body, request.Headers, this);
                }
                catch (Exception)
                {
                    await SendJsonErrorAsync(stream, 500, -32603, "Internal error", timeout.Token, null).ConfigureAwait(false);
                    return;
                }

                await SendAsync(stream, outcome.Status, outcome.Body, timeout.Token, null).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (Exception) { }
        finally
        {
            _clients.TryRemove(socket, out _);
            _connectionLimits.Release();
            try { socket.Shutdown(SocketShutdown.Both); } catch (Exception) { }
            try { socket.Dispose(); } catch (Exception) { }
        }
    }

    void ValidateRequestHead(VoxMcpHttpRequest request)
    {
        if (!IsAllowedHost(request.Header("host"), _port))
            throw new VoxMcpHttpException(403, "Forbidden");
        if (!IsAllowedOrigin(request.Header("origin"), _port))
            throw new VoxMcpHttpException(403, "Forbidden");
        if (!IsAuthorized(request.Header("authorization")))
            throw new VoxMcpHttpException(401, "Unauthorized", "WWW-Authenticate: " + AuthRealm);
        if (!string.Equals(request.Target, "/mcp", StringComparison.Ordinal))
            throw new VoxMcpHttpException(404, "Not Found");
        if (!string.Equals(request.Method, "POST", StringComparison.Ordinal))
            throw new VoxMcpHttpException(405, "Method Not Allowed", "Allow: POST");

        string contentType = request.Header("content-type") ?? string.Empty;
        int semicolon = contentType.IndexOf(';');
        string mediaType = (semicolon >= 0 ? contentType.Substring(0, semicolon) : contentType).Trim();
        if (!string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw new VoxMcpHttpException(415, "Unsupported Media Type");
        if (!AcceptsJson(request.Header("accept")))
            throw new VoxMcpHttpException(406, "Not Acceptable");
    }

    static bool IsAllowedHost(string host, int port)
    {
        if (string.IsNullOrEmpty(host)) return false;
        string portText = port.ToString(CultureInfo.InvariantCulture);
        return host.Equals("127.0.0.1:" + portText, StringComparison.OrdinalIgnoreCase)
            || host.Equals("localhost:" + portText, StringComparison.OrdinalIgnoreCase);
    }

    static bool IsAllowedOrigin(string origin, int port)
    {
        if (origin == null) return true;
        string portText = port.ToString(CultureInfo.InvariantCulture);
        return origin.Equals("http://127.0.0.1:" + portText, StringComparison.OrdinalIgnoreCase)
            || origin.Equals("http://localhost:" + portText, StringComparison.OrdinalIgnoreCase);
    }

    bool IsAuthorized(string header)
    {
        const string scheme = "Bearer ";
        if (string.IsNullOrEmpty(header)
            || header.Length <= scheme.Length
            || !header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return false;

        byte[] supplied = Encoding.UTF8.GetBytes(header.Substring(scheme.Length));
        byte[] expected = Encoding.UTF8.GetBytes(_token);
        return supplied.Length == expected.Length && CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    static bool AcceptsJson(string accept)
    {
        if (string.IsNullOrWhiteSpace(accept)) return true;
        string[] parts = accept.Split(',');
        for (int i = 0; i < parts.Length; i++)
        {
            string media = parts[i].Split(';')[0].Trim();
            if (media.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || media.Equals("application/*", StringComparison.OrdinalIgnoreCase)
                || media.Equals("*/*", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static Task SendJsonErrorAsync(NetworkStream stream, int status, int code, string message, CancellationToken ct, string extraHeader)
    {
        byte[] body = VoxMcpProtocol.BuildHttpError(status, code, message).Body;
        return SendAsync(stream, status, body, ct, extraHeader);
    }

    static async Task SendAsync(NetworkStream stream, int status, byte[] body, CancellationToken ct, string extraHeader)
    {
        body = body ?? Array.Empty<byte>();
        var builder = new StringBuilder(256);
        builder.Append("HTTP/1.1 ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ')
            .Append(ReasonPhrase(status)).Append("\r\n");
        if (body.Length > 0)
            builder.Append("Content-Type: application/json\r\n");
        builder.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        builder.Append("Cache-Control: no-store\r\n");
        builder.Append("X-Content-Type-Options: nosniff\r\n");
        builder.Append("Connection: close\r\n");
        if (extraHeader != null)
            builder.Append(extraHeader).Append("\r\n");
        builder.Append("\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(builder.ToString());
        byte[] response = new byte[headerBytes.Length + body.Length];
        Buffer.BlockCopy(headerBytes, 0, response, 0, headerBytes.Length);
        if (body.Length > 0)
            Buffer.BlockCopy(body, 0, response, headerBytes.Length, body.Length);

        await stream.WriteAsync(response.AsMemory(0, response.Length), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    static string ReasonPhrase(int status)
    {
        switch (status)
        {
            case 200: return "OK";
            case 202: return "Accepted";
            case 400: return "Bad Request";
            case 401: return "Unauthorized";
            case 403: return "Forbidden";
            case 404: return "Not Found";
            case 405: return "Method Not Allowed";
            case 406: return "Not Acceptable";
            case 411: return "Length Required";
            case 413: return "Payload Too Large";
            case 415: return "Unsupported Media Type";
            case 417: return "Expectation Failed";
            case 431: return "Request Header Fields Too Large";
            case 500: return "Internal Server Error";
            case 503: return "Service Unavailable";
            case 505: return "HTTP Version Not Supported";
            default: return "Status";
        }
    }
}
