using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AutomaticChiselling;

namespace AutoChiselMcpBridge;

public static class VoxMcpBridge
{
    const int MaxLineBytes = 128 * 1024;
    const int MaxResponseBytes = 256 * 1024;
    static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    static readonly JsonWriterOptions WriterOptions = new JsonWriterOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    sealed class LineRead
    {
        public bool EndOfStream;
        public bool TooLong;
        public string Line;
    }

    sealed class BoundedLineReader
    {
        readonly Stream _stream;
        readonly byte[] _buffer = new byte[4096];
        int _start;
        int _end;

        public BoundedLineReader(Stream stream)
        {
            _stream = stream;
        }

        public async Task<LineRead> ReadAsync(CancellationToken ct)
        {
            using (var line = new MemoryStream())
            {
                bool tooLong = false;
                bool sawAny = false;
                while (true)
                {
                    if (_start >= _end)
                    {
                        _end = await _stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), ct).ConfigureAwait(false);
                        _start = 0;
                        if (_end <= 0)
                        {
                            if (!sawAny) return new LineRead { EndOfStream = true };
                            break;
                        }
                    }

                    byte value = _buffer[_start++];
                    sawAny = true;
                    if (value == (byte)'\n') break;
                    if (!tooLong)
                    {
                        if (line.Length >= MaxLineBytes)
                        {
                            tooLong = true;
                            line.SetLength(0);
                        }
                        else
                        {
                            line.WriteByte(value);
                        }
                    }
                }

                if (tooLong) return new LineRead { TooLong = true };
                byte[] bytes = line.ToArray();
                int length = bytes.Length;
                if (length > 0 && bytes[length - 1] == (byte)'\r') length--;
                return new LineRead { Line = Encoding.UTF8.GetString(bytes, 0, length) };
            }
        }
    }

    sealed class GatewayResult
    {
        public JsonElement Result;
        public int JsonRpcErrorCode;
        public string JsonRpcErrorMessage;
        public bool HasJsonRpcError;
    }

    sealed class AttemptResult
    {
        public int Status;
        public byte[] Body;
    }

    static bool IsKnownTool(string name)
    {
        return name == VoxMcpContract.ToolGetTask
            || name == VoxMcpContract.ToolSubmitDsl
            || name == VoxMcpContract.ToolGetStatus
            || name == VoxMcpContract.ToolPushModel
            || name == VoxMcpContract.ToolGetModel
            || name == VoxMcpContract.ToolGetModelStats
            || name == VoxMcpContract.ToolGetGeneratorKit;
    }

    static bool IsMutationTool(string name)
    {
        return name == VoxMcpContract.ToolSubmitDsl || name == VoxMcpContract.ToolPushModel;
    }

    public static async Task<int> RunAsync(Stream input, Stream output, TextWriter error, CancellationToken ct)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            PooledConnectionLifetime = TimeSpan.FromSeconds(10),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = System.Net.DecompressionMethods.None
        };
        using (var http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan })
        {
            var reader = new BoundedLineReader(input);
            while (!ct.IsCancellationRequested)
            {
                LineRead read = await reader.ReadAsync(ct).ConfigureAwait(false);
                if (read.EndOfStream) break;
                if (read.TooLong)
                {
                    await WriteErrorAsync(output, null, -32700, "Parse error", null, ct).ConfigureAwait(false);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(read.Line)) continue;

                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(read.Line);
                }
                catch (JsonException)
                {
                    await WriteErrorAsync(output, null, -32700, "Parse error", null, ct).ConfigureAwait(false);
                    continue;
                }

                using (document)
                {
                    JsonElement root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object
                        || !root.TryGetProperty("jsonrpc", out JsonElement version)
                        || version.ValueKind != JsonValueKind.String
                        || version.GetString() != "2.0")
                    {
                        await WriteErrorAsync(output, null, -32600, "Invalid Request", null, ct).ConfigureAwait(false);
                        continue;
                    }

                    bool hasId = root.TryGetProperty("id", out JsonElement idElement);
                    JsonElement? id = null;
                    if (hasId)
                    {
                        if (idElement.ValueKind != JsonValueKind.String
                            && idElement.ValueKind != JsonValueKind.Number
                            && idElement.ValueKind != JsonValueKind.Null)
                        {
                            await WriteErrorAsync(output, null, -32600, "Invalid Request", null, ct).ConfigureAwait(false);
                            continue;
                        }
                        id = idElement.Clone();
                    }

                    if (!root.TryGetProperty("method", out JsonElement methodElement)
                        || methodElement.ValueKind != JsonValueKind.String)
                    {
                        if (hasId) await WriteErrorAsync(output, id, -32600, "Invalid Request", null, ct).ConfigureAwait(false);
                        continue;
                    }
                    string method = methodElement.GetString();
                    if (!hasId) continue;

                    JsonElement paramsElement = default;
                    bool hasParams = root.TryGetProperty("params", out paramsElement)
                        && paramsElement.ValueKind != JsonValueKind.Null;
                    if (hasParams && paramsElement.ValueKind != JsonValueKind.Object)
                    {
                        await WriteErrorAsync(output, id, -32602, "Invalid params", null, ct).ConfigureAwait(false);
                        continue;
                    }

                    switch (method)
                    {
                        case "initialize":
                            await WriteInitializeAsync(output, id, hasParams ? paramsElement : default, ct).ConfigureAwait(false);
                            break;
                        case "notifications/initialized":
                            await WriteResultAsync(output, id, EmptyObject(), ct).ConfigureAwait(false);
                            break;
                        case "ping":
                            await WriteResultAsync(output, id, EmptyObject(), ct).ConfigureAwait(false);
                            break;
                        case "tools/list":
                            await WriteToolsListAsync(output, id, ct).ConfigureAwait(false);
                            break;
                        case "tools/call":
                            await HandleToolCallAsync(output, id, hasParams ? paramsElement : default, hasParams, http, ct).ConfigureAwait(false);
                            break;
                        default:
                            await WriteErrorAsync(output, id, -32601, "Method not found", null, ct).ConfigureAwait(false);
                            break;
                    }
                }
            }
        }
        return 0;
    }

    /// <summary>Validates the packaged bridge in-process against the offline MCP handshake.</summary>
    public static async Task<int> RunSelfCheckAsync(Stream output, CancellationToken ct)
    {
        string previousHome = null;
        int toolCount = 0;
        try
        {
            previousHome = Environment.GetEnvironmentVariable(VoxMcpDiscovery.HomeEnv);
            string offlineHome = Path.Combine(Path.GetTempPath(), "autochisel-mcp-selfcheck-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable(VoxMcpDiscovery.HomeEnv, offlineHome);

            string requests =
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-11-25\",\"capabilities\":{},\"clientInfo\":{\"name\":\"autochisel-self-check\",\"version\":\"1.0.0\"}}}\n" +
                "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n" +
                "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}\n" +
                "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"get_status\",\"arguments\":{}}}\n";
            byte[] requestBytes = Encoding.UTF8.GetBytes(requests);
            using (var input = new MemoryStream(requestBytes))
            using (var captured = new MemoryStream())
            {
                int exitCode = await RunAsync(input, captured, TextWriter.Null, ct).ConfigureAwait(false);
                if (exitCode != 0) throw new InvalidOperationException("Bridge run failed.");

                string text = Encoding.UTF8.GetString(captured.ToArray());
                var lines = new List<string>();
                foreach (string raw in text.Split('\n'))
                {
                    string line = raw.TrimEnd('\r');
                    if (line.Length > 0) lines.Add(line);
                }
                if (lines.Count != 3) throw new InvalidOperationException("Unexpected self-check output.");

                using (JsonDocument init = JsonDocument.Parse(lines[0]))
                {
                    JsonElement result = init.RootElement.GetProperty("result");
                    if (result.GetProperty("protocolVersion").GetString() != VoxMcpContract.DefaultLegacyProtocolVersion)
                        throw new InvalidOperationException("Protocol mismatch.");
                    JsonElement serverInfo = result.GetProperty("serverInfo");
                    if (serverInfo.GetProperty("name").GetString() != VoxMcpContract.ServerName
                        || serverInfo.GetProperty("version").GetString() != VoxMcpContract.ServerVersion)
                        throw new InvalidOperationException("Server identity mismatch.");
                }

                using (JsonDocument tools = JsonDocument.Parse(lines[1]))
                {
                    JsonElement array = tools.RootElement.GetProperty("result").GetProperty("tools");
                    toolCount = array.GetArrayLength();
                    if (toolCount != 7) throw new InvalidOperationException("Tool count mismatch.");
                    string[] expected = { VoxMcpContract.ToolGetTask, VoxMcpContract.ToolSubmitDsl,
                        VoxMcpContract.ToolGetStatus, VoxMcpContract.ToolPushModel,
                        VoxMcpContract.ToolGetModel, VoxMcpContract.ToolGetModelStats,
                        VoxMcpContract.ToolGetGeneratorKit };
                    foreach (string name in expected)
                    {
                        bool found = false;
                        for (int i = 0; i < toolCount; i++)
                        {
                            if (array[i].TryGetProperty("name", out JsonElement toolName)
                                && toolName.GetString() == name) { found = true; break; }
                        }
                        if (!found) throw new InvalidOperationException("Missing tool.");
                    }
                }

                using (JsonDocument status = JsonDocument.Parse(lines[2]))
                {
                    JsonElement result = status.RootElement.GetProperty("result");
                    if (result.TryGetProperty("isError", out JsonElement isError) && isError.GetBoolean())
                        throw new InvalidOperationException("Offline status must succeed.");
                    string payloadText = result.GetProperty("content")[0].GetProperty("text").GetString();
                    using (JsonDocument payload = JsonDocument.Parse(payloadText))
                    {
                        JsonElement root = payload.RootElement;
                        if (root.GetProperty("connected").GetBoolean()
                            || root.GetProperty("game").GetString() != "offline"
                            || root.GetProperty("serverName").GetString() != VoxMcpContract.ServerName
                            || root.GetProperty("serverVersion").GetString() != VoxMcpContract.ServerVersion
                            || root.GetProperty("allowModelRead").GetBoolean())
                            throw new InvalidOperationException("Offline status mismatch.");
                    }
                }
            }

            byte[] success = WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("ok", true);
                w.WriteNumber("layoutVersion", 1);
                w.WriteString("serverName", VoxMcpContract.ServerName);
                w.WriteString("serverVersion", VoxMcpContract.ServerVersion);
                w.WriteString("protocolVersion", VoxMcpContract.DefaultLegacyProtocolVersion);
                w.WriteNumber("toolCount", toolCount);
                w.WriteBoolean("offlineStatus", true);
                w.WriteEndObject();
            });
            await output.WriteAsync(success.AsMemory(0, success.Length), ct).ConfigureAwait(false);
            await output.WriteAsync(new byte[] { (byte)'\n' }, ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
            return 0;
        }
        catch (Exception)
        {
            try
            {
                byte[] failure = WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("ok", false);
                    w.WriteString("error", "self_check_failed");
                    w.WriteEndObject();
                });
                await output.WriteAsync(failure.AsMemory(0, failure.Length), CancellationToken.None).ConfigureAwait(false);
                await output.WriteAsync(new byte[] { (byte)'\n' }, CancellationToken.None).ConfigureAwait(false);
                await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) { }
            return 1;
        }
        finally
        {
            try { Environment.SetEnvironmentVariable(VoxMcpDiscovery.HomeEnv, previousHome); } catch (Exception) { }
        }
    }

    static JsonElement EmptyObject()
    {
        using (JsonDocument doc = JsonDocument.Parse("{}"))
            return doc.RootElement.Clone();
    }

    static async Task WriteInitializeAsync(Stream output, JsonElement? id, JsonElement parameters, CancellationToken ct)
    {
        string negotiated = VoxMcpContract.DefaultLegacyProtocolVersion;
        if (parameters.ValueKind == JsonValueKind.Object
            && parameters.TryGetProperty("protocolVersion", out JsonElement requested)
            && requested.ValueKind == JsonValueKind.String)
        {
            string version = requested.GetString();
            if (Array.IndexOf(VoxMcpContract.LegacyProtocolVersions, version) >= 0)
                negotiated = version;
        }

        byte[] payload = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            WriteId(w, id);
            w.WritePropertyName("result");
            w.WriteStartObject();
            w.WriteString("protocolVersion", negotiated);
            w.WritePropertyName("capabilities");
            w.WriteStartObject();
            w.WritePropertyName("tools");
            w.WriteStartObject();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WritePropertyName("serverInfo");
            w.WriteStartObject();
            w.WriteString("name", VoxMcpContract.ServerName);
            w.WriteString("version", VoxMcpContract.ServerVersion);
            w.WriteEndObject();
            w.WriteString("instructions", VoxMcpContract.Instructions);
            w.WriteEndObject();
            w.WriteEndObject();
        });
        await WriteRawAsync(output, payload, ct).ConfigureAwait(false);
    }

    static async Task WriteToolsListAsync(Stream output, JsonElement? id, CancellationToken ct)
    {
        byte[] payload = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            WriteId(w, id);
            w.WritePropertyName("result");
            w.WriteStartObject();
            w.WritePropertyName("tools");
            VoxMcpContract.WriteTools(w);
            w.WriteEndObject();
            w.WriteEndObject();
        });
        await WriteRawAsync(output, payload, ct).ConfigureAwait(false);
    }

    static async Task HandleToolCallAsync(Stream output, JsonElement? id, JsonElement parameters, bool hasParams,
        HttpClient http, CancellationToken ct)
    {
        if (!hasParams
            || !parameters.TryGetProperty("name", out JsonElement nameElement)
            || nameElement.ValueKind != JsonValueKind.String)
        {
            await WriteErrorAsync(output, id, -32602, "Invalid params: tool name is required", null, ct).ConfigureAwait(false);
            return;
        }

        string toolName = nameElement.GetString();
        if (!IsKnownTool(toolName))
        {
            await WriteErrorAsync(output, id, -32602, "Unknown tool", null, ct).ConfigureAwait(false);
            return;
        }

        JsonElement? arguments = null;
        if (parameters.TryGetProperty("arguments", out JsonElement argumentsElement)
            && argumentsElement.ValueKind != JsonValueKind.Null)
        {
            if (argumentsElement.ValueKind != JsonValueKind.Object)
            {
                await WriteErrorAsync(output, id, -32602, "Invalid params: arguments must be an object", null, ct).ConfigureAwait(false);
                return;
            }
            arguments = argumentsElement.Clone();
        }

        GatewayResult result = await CallGatewayAsync(toolName, arguments, http, ct).ConfigureAwait(false);
        if (result.HasJsonRpcError)
        {
            await WriteErrorAsync(output, id, result.JsonRpcErrorCode, result.JsonRpcErrorMessage, null, ct).ConfigureAwait(false);
            return;
        }
        await WriteResultAsync(output, id, result.Result, ct).ConfigureAwait(false);
    }

    static async Task<GatewayResult> CallGatewayAsync(string toolName, JsonElement? arguments, HttpClient http, CancellationToken ct)
    {
        if (!VoxMcpDiscovery.TryRead(out VoxMcpDiscoveryRecord first, out _))
            return OfflineResult(toolName, "game_offline");

        try
        {
            AttemptResult attempt = await PostAndReadAttemptAsync(first, toolName, arguments, http, ct).ConfigureAwait(false);
            if (attempt.Status == 401)
            {
                if (IsMutationTool(toolName))
                {
                    bool changed = VoxMcpDiscovery.TryRead(out VoxMcpDiscoveryRecord current, out _)
                        && !SameSession(first, current);
                    return OfflineResult(toolName, changed ? "game_restarted" : "game_offline");
                }

                if (!VoxMcpDiscovery.TryRead(out VoxMcpDiscoveryRecord second, out _) || SameSession(first, second))
                    return OfflineResult(toolName, "game_offline");

                attempt = await PostAndReadAttemptAsync(second, toolName, arguments, http, ct).ConfigureAwait(false);
                if (attempt.Status == 401)
                    return OfflineResult(toolName, "game_offline");
            }

            if (attempt.Status != 200 || attempt.Body == null)
                return OfflineResult(toolName, "game_offline");

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(attempt.Body);
            }
            catch (JsonException)
            {
                return OfflineResult(toolName, "game_offline");
            }
            using (document)
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return OfflineResult(toolName, "game_offline");
                if (root.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.Object)
                {
                    int code = error.TryGetProperty("code", out JsonElement codeElement) && codeElement.ValueKind == JsonValueKind.Number
                        && codeElement.TryGetInt32(out int parsedCode) ? parsedCode : -32603;
                    string message = error.TryGetProperty("message", out JsonElement messageElement) && messageElement.ValueKind == JsonValueKind.String
                        ? messageElement.GetString() : "Gateway error";
                    return new GatewayResult { HasJsonRpcError = true, JsonRpcErrorCode = code, JsonRpcErrorMessage = message };
                }
                if (!root.TryGetProperty("result", out JsonElement resultElement) || resultElement.ValueKind != JsonValueKind.Object)
                    return OfflineResult(toolName, "game_offline");
                return new GatewayResult { Result = resultElement.Clone() };
            }
        }
        catch (HttpRequestException)
        {
            return OfflineResult(toolName, "game_offline");
        }
        catch (IOException)
        {
            return OfflineResult(toolName, "game_offline");
        }
        catch (OperationCanceledException)
        {
            return OfflineResult(toolName, "game_offline");
        }
    }

    static async Task<AttemptResult> PostAndReadAttemptAsync(VoxMcpDiscoveryRecord discovery, string toolName,
        JsonElement? arguments, HttpClient http, CancellationToken ct)
    {
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(RequestTimeout);
            using (HttpResponseMessage response = await PostToolAsync(discovery, toolName, arguments, http, deadline.Token).ConfigureAwait(false))
            {
                int status = (int)response.StatusCode;
                if (status != 200) return new AttemptResult { Status = status };
                byte[] body = await ReadLimitedAsync(response.Content, MaxResponseBytes, deadline.Token).ConfigureAwait(false);
                return new AttemptResult { Status = status, Body = body };
            }
        }
    }

    static bool SameSession(VoxMcpDiscoveryRecord a, VoxMcpDiscoveryRecord b)
    {
        return string.Equals(a.SessionId, b.SessionId, StringComparison.Ordinal)
            && string.Equals(a.Token, b.Token, StringComparison.Ordinal)
            && string.Equals(a.Url, b.Url, StringComparison.Ordinal);
    }

    static async Task<HttpResponseMessage> PostToolAsync(VoxMcpDiscoveryRecord discovery, string toolName,
        JsonElement? arguments, HttpClient http, CancellationToken ct)
    {
        byte[] body = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteNumber("id", 1);
            w.WriteString("method", "tools/call");
            w.WritePropertyName("params");
            w.WriteStartObject();
            w.WriteString("name", toolName);
            if (arguments.HasValue)
            {
                w.WritePropertyName("arguments");
                arguments.Value.WriteTo(w);
            }
            w.WriteEndObject();
            w.WriteEndObject();
        });

        using (var request = new HttpRequestMessage(HttpMethod.Post, discovery.Url))
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + discovery.Token);
            request.Headers.Accept.TryParseAdd("application/json");
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content = content;
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
    }

    static async Task<byte[]> ReadLimitedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        using (Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        using (var memory = new MemoryStream())
        {
            var buffer = new byte[8192];
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read <= 0) break;
                if (memory.Length + read > maxBytes) return null;
                memory.Write(buffer, 0, read);
            }
            return memory.ToArray();
        }
    }

    static GatewayResult OfflineResult(string toolName, string errorCode)
    {
        if (toolName == VoxMcpContract.ToolGetStatus)
        {
            string status = JsonSerializer.Serialize(new
            {
                connected = false,
                game = "offline",
                serverName = VoxMcpContract.ServerName,
                serverVersion = VoxMcpContract.ServerVersion,
                pendingTask = false,
                pendingPushes = 0,
                pendingPushCapacity = VoxMcpContract.MaxPendingPushes,
                modelAvailable = false,
                modelRevision = (string)null,
                allowModelRead = false
            });
            return new GatewayResult { Result = ToolResult(status, false) };
        }

        string error = JsonSerializer.Serialize(new
        {
            connected = false,
            error = errorCode
        });
        return new GatewayResult { Result = ToolResult(error, true) };
    }

    static JsonElement ToolResult(string text, bool isError)
    {
        return JsonSerializer.SerializeToElement(new
        {
            content = new[] { new { type = "text", text } },
            isError
        });
    }

    static async Task WriteResultAsync(Stream output, JsonElement? id, JsonElement result, CancellationToken ct)
    {
        byte[] payload = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            WriteId(w, id);
            w.WritePropertyName("result");
            result.WriteTo(w);
            w.WriteEndObject();
        });
        await WriteRawAsync(output, payload, ct).ConfigureAwait(false);
    }

    static async Task WriteErrorAsync(Stream output, JsonElement? id, int code, string message, JsonElement? data, CancellationToken ct)
    {
        byte[] payload = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            WriteId(w, id);
            w.WritePropertyName("error");
            w.WriteStartObject();
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            if (data.HasValue)
            {
                w.WritePropertyName("data");
                data.Value.WriteTo(w);
            }
            w.WriteEndObject();
            w.WriteEndObject();
        });
        await WriteRawAsync(output, payload, ct).ConfigureAwait(false);
    }

    static void WriteId(Utf8JsonWriter w, JsonElement? id)
    {
        if (id.HasValue) id.Value.WriteTo(w);
        else w.WriteNullValue();
    }

    static byte[] WriteJson(Action<Utf8JsonWriter> write)
    {
        using (var stream = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(stream, WriterOptions))
            {
                write(writer);
            }
            return stream.ToArray();
        }
    }

    static async Task WriteRawAsync(Stream output, byte[] payload, CancellationToken ct)
    {
        await output.WriteAsync(payload.AsMemory(0, payload.Length), ct).ConfigureAwait(false);
        await output.WriteAsync(new byte[] { (byte)'\n' }, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }
}
