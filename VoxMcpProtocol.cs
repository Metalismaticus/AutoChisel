using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AutomaticChiselling;

internal sealed class VoxMcpOutcome
{
    public int Status;
    public byte[] Body;
}

internal static class VoxMcpProtocol
{
    const string MetaProtocolVersion = "io.modelcontextprotocol/protocolVersion";
    const string MetaClientCapabilities = "io.modelcontextprotocol/clientCapabilities";
    const string MetaServerInfo = "io.modelcontextprotocol/serverInfo";
    const string ToolGetTask = VoxMcpContract.ToolGetTask;
    const string ToolSubmitDsl = VoxMcpContract.ToolSubmitDsl;
    const string ToolGetStatus = VoxMcpContract.ToolGetStatus;
    const string ToolPushModel = VoxMcpContract.ToolPushModel;
    const string ToolGetModel = VoxMcpContract.ToolGetModel;
    const string ToolGetModelStats = VoxMcpContract.ToolGetModelStats;
    const string ToolGetGeneratorKit = VoxMcpContract.ToolGetGeneratorKit;
    const int CacheTtlMs = 300000;
    const string CacheScope = "private";

    const string Instructions = VoxMcpContract.Instructions;

    static readonly JsonWriterOptions WriterOptions = new JsonWriterOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static VoxMcpOutcome BuildHttpError(int status, int code, string message)
    {
        return Error(status, null, code, message);
    }

    public static int ErrorCodeForStatus(int status)
    {
        if (status == 401 || status == 403) return -32001;
        return -32600;
    }

    public static VoxMcpOutcome Handle(byte[] body, Dictionary<string, string> headers, VoxMcpServer server)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return Error(400, null, -32700, "Parse error");
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Error(400, null, -32600, "Invalid Request");

            if (!root.TryGetProperty("jsonrpc", out JsonElement jsonrpc)
                || jsonrpc.ValueKind != JsonValueKind.String
                || jsonrpc.GetString() != "2.0")
                return Error(400, null, -32600, "Invalid Request");

            JsonElement? id = null;
            bool hasId = root.TryGetProperty("id", out JsonElement idElement);
            if (hasId)
            {
                if (idElement.ValueKind != JsonValueKind.String
                    && idElement.ValueKind != JsonValueKind.Number
                    && idElement.ValueKind != JsonValueKind.Null)
                    return Error(400, null, -32600, "Invalid Request");
                id = idElement;
            }

            if (!root.TryGetProperty("method", out JsonElement methodElement)
                || methodElement.ValueKind != JsonValueKind.String)
                return Error(400, id, -32600, "Invalid Request");

            string method = methodElement.GetString();
            JsonElement paramsElement = default;
            bool hasParams = root.TryGetProperty("params", out paramsElement) && paramsElement.ValueKind != JsonValueKind.Null;
            if (hasParams && paramsElement.ValueKind != JsonValueKind.Object)
                return Error(400, id, -32602, "Invalid params");

            if (!hasId)
                return new VoxMcpOutcome { Status = 202, Body = null };

            headers.TryGetValue("mcp-protocol-version", out string headerVersion);
            bool hasParamsObject = hasParams && paramsElement.ValueKind == JsonValueKind.Object;
            JsonElement meta = default;
            bool hasMeta = hasParamsObject
                && paramsElement.TryGetProperty("_meta", out meta)
                && meta.ValueKind == JsonValueKind.Object;
            string metaVersion = null;
            if (hasMeta && meta.TryGetProperty(MetaProtocolVersion, out JsonElement metaVersionElement)
                && metaVersionElement.ValueKind == JsonValueKind.String)
                metaVersion = metaVersionElement.GetString();

            bool isLegacyInitialize = method == "initialize";
            bool modern = !isLegacyInitialize
                && (metaVersion != null
                    || string.Equals(headerVersion, VoxMcpServer.ModernProtocolVersion, StringComparison.Ordinal)
                    || (headerVersion != null && headerVersion.StartsWith("2026-", StringComparison.Ordinal)));

            if (modern)
            {
                if (headerVersion == null)
                    return Error(400, id, -32020, "Header mismatch: missing MCP-Protocol-Version header");
                if (metaVersion == null)
                    return Error(400, id, -32602, "Invalid params: missing required _meta protocolVersion");
                if (!string.Equals(headerVersion, metaVersion, StringComparison.Ordinal))
                    return Error(400, id, -32020, "Header mismatch: MCP-Protocol-Version does not match request _meta");
                if (!string.Equals(metaVersion, VoxMcpServer.ModernProtocolVersion, StringComparison.Ordinal))
                {
                    return Error(400, id, -32022, "Unsupported protocol version", w =>
                    {
                        w.WriteStartObject();
                        w.WritePropertyName("supported");
                        WriteStringArray(w, VoxMcpServer.SupportedProtocolVersions);
                        w.WriteString("requested", metaVersion);
                        w.WriteEndObject();
                    });
                }
                if (!hasMeta || !meta.TryGetProperty(MetaClientCapabilities, out JsonElement caps)
                    || caps.ValueKind != JsonValueKind.Object)
                    return Error(400, id, -32602, "Invalid params: missing required _meta clientCapabilities");

                if (!headers.TryGetValue("mcp-method", out string headerMethod)
                    || !string.Equals(headerMethod, method, StringComparison.Ordinal))
                    return Error(400, id, -32020, "Header mismatch: Mcp-Method does not match request method");

                if (method == "tools/call")
                {
                    if (!headers.TryGetValue("mcp-name", out string encodedName)
                        || !TryDecodeHeaderValue(encodedName, out string headerName))
                        return Error(400, id, -32020, "Header mismatch: missing or malformed Mcp-Name header");
                    if (!hasParamsObject || !paramsElement.TryGetProperty("name", out JsonElement nameElement)
                        || nameElement.ValueKind != JsonValueKind.String)
                        return Error(400, id, -32602, "Invalid params: tool name is required");
                    if (!string.Equals(headerName, nameElement.GetString(), StringComparison.Ordinal))
                        return Error(400, id, -32020, "Header mismatch: Mcp-Name does not match tool name");
                }

                return HandleModern(method, id, hasParamsObject ? paramsElement : default, hasParamsObject, server);
            }

            if (headerVersion != null && Array.IndexOf(VoxMcpServer.LegacyProtocolVersions, headerVersion) < 0)
            {
                return Error(400, id, -32022, "Unsupported protocol version", w =>
                {
                    w.WriteStartObject();
                    w.WritePropertyName("supported");
                    WriteStringArray(w, VoxMcpServer.SupportedProtocolVersions);
                    w.WriteString("requested", headerVersion);
                    w.WriteEndObject();
                });
            }

            return HandleLegacy(method, id, hasParamsObject ? paramsElement : default, hasParamsObject, server);
        }
    }

    static VoxMcpOutcome HandleModern(string method, JsonElement? id, JsonElement parameters, bool hasParams, VoxMcpServer server)
    {
        switch (method)
        {
            case "server/discover":
                return Ok(id, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("resultType", "complete");
                    w.WritePropertyName("supportedVersions");
                    WriteStringArray(w, VoxMcpServer.SupportedProtocolVersions);
                    w.WritePropertyName("capabilities");
                    WriteCapabilities(w);
                    w.WriteString("instructions", Instructions);
                    WriteCacheFields(w);
                    WriteServerMeta(w);
                    w.WriteEndObject();
                });
            case "tools/list":
                return Ok(id, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("resultType", "complete");
                    w.WritePropertyName("tools");
                    WriteTools(w);
                    WriteCacheFields(w);
                    WriteServerMeta(w);
                    w.WriteEndObject();
                });
            case "tools/call":
                return HandleToolsCall(id, parameters, hasParams, true, server);
            default:
                return Error(404, id, -32601, "Method not found");
        }
    }

    static VoxMcpOutcome HandleLegacy(string method, JsonElement? id, JsonElement parameters, bool hasParams, VoxMcpServer server)
    {
        switch (method)
        {
            case "initialize":
                string negotiated = VoxMcpServer.DefaultLegacyProtocolVersion;
                if (hasParams && parameters.TryGetProperty("protocolVersion", out JsonElement requested)
                    && requested.ValueKind == JsonValueKind.String
                    && Array.IndexOf(VoxMcpServer.LegacyProtocolVersions, requested.GetString()) >= 0)
                    negotiated = requested.GetString();

                return Ok(id, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("protocolVersion", negotiated);
                    w.WritePropertyName("capabilities");
                    WriteCapabilities(w);
                    w.WritePropertyName("serverInfo");
                    WriteServerIdentity(w);
                    w.WriteString("instructions", Instructions);
                    w.WriteEndObject();
                });
            case "notifications/initialized":
                return Ok(id, w => { w.WriteStartObject(); w.WriteEndObject(); });
            case "ping":
                return Ok(id, w => { w.WriteStartObject(); w.WriteEndObject(); });
            case "tools/list":
                return Ok(id, w =>
                {
                    w.WriteStartObject();
                    w.WritePropertyName("tools");
                    WriteTools(w);
                    w.WriteEndObject();
                });
            case "tools/call":
                return HandleToolsCall(id, parameters, hasParams, false, server);
            default:
                return Error(200, id, -32601, "Method not found");
        }
    }

    static VoxMcpOutcome HandleToolsCall(JsonElement? id, JsonElement parameters, bool hasParams, bool modern, VoxMcpServer server)
    {
        if (!hasParams || !parameters.TryGetProperty("name", out JsonElement nameElement)
            || nameElement.ValueKind != JsonValueKind.String)
            return Error(200, id, -32602, "Invalid params: tool name is required");

        string toolName = nameElement.GetString();
        JsonElement arguments = default;
        bool hasArguments = false;
        if (parameters.TryGetProperty("arguments", out JsonElement argumentsElement)
            && argumentsElement.ValueKind != JsonValueKind.Null)
        {
            if (argumentsElement.ValueKind != JsonValueKind.Object)
                return Error(200, id, -32602, "Invalid params: arguments must be an object");
            arguments = argumentsElement;
            hasArguments = true;
        }

        if (toolName == ToolGetTask)
        {
            if (hasArguments && !HasOnlyArguments(arguments, false, false, false))
                return Error(200, id, -32602, "Invalid params: unexpected arguments");

            string text;
            if (server.TryGetCurrentTask(out string requestId, out string prompt))
            {
                text = Encoding.UTF8.GetString(WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("requestId", requestId);
                    w.WriteString("prompt", prompt);
                    w.WriteEndObject();
                }));
            }
            else
            {
                text = "{\"requestId\":null,\"prompt\":null}";
            }
            return WriteToolResult(id, modern, text, false);
        }

        if (toolName == ToolSubmitDsl)
        {
            if (hasArguments && !HasOnlyArguments(arguments, true, true, false))
                return Error(200, id, -32602, "Invalid params: unexpected arguments");
            if (!hasArguments
                || !arguments.TryGetProperty("requestId", out JsonElement requestIdElement)
                || requestIdElement.ValueKind != JsonValueKind.String
                || !arguments.TryGetProperty("dsl", out JsonElement dslElement)
                || dslElement.ValueKind != JsonValueKind.String)
                return Error(200, id, -32602, "Invalid params: requestId and dsl strings are required");

            string requestId = requestIdElement.GetString();
            string dsl = dslElement.GetString();
            if (requestId.Length > 256 || dsl.Length > VoxMcpServer.MaxDslChars)
                return Error(200, id, -32602, "Invalid params: requestId or dsl exceeds bounds");

            bool accepted = server.TryCompleteTask(requestId, dsl);
            string text = Encoding.UTF8.GetString(WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteBoolean("accepted", accepted);
                if (accepted)
                    w.WriteString("requestId", requestId);
                else
                    w.WriteString("error", "stale_request_id");
                w.WriteEndObject();
            }));
            return WriteToolResult(id, modern, text, !accepted);
        }

        if (toolName == ToolGetStatus)
        {
            if (hasArguments && !HasOnlyArguments(arguments, false, false, false))
                return Error(200, id, -32602, "Invalid params: unexpected arguments");
            return WriteToolResult(id, modern, server.GetStatusJson(), false);
        }

        if (toolName == ToolPushModel)
        {
            if (hasArguments && !HasOnlyArguments(arguments, true, true, true))
                return Error(200, id, -32602, "Invalid params: unexpected arguments");
            if (!hasArguments
                || !arguments.TryGetProperty("requestId", out JsonElement pushRequestElement)
                || pushRequestElement.ValueKind != JsonValueKind.String
                || !arguments.TryGetProperty("dsl", out JsonElement pushDslElement)
                || pushDslElement.ValueKind != JsonValueKind.String)
                return Error(200, id, -32602, "Invalid params: requestId and dsl strings are required");

            string pushRequestId = pushRequestElement.GetString();
            string pushDsl = pushDslElement.GetString();
            if (pushRequestId.Length < 1 || pushRequestId.Length > VoxMcpContract.MaxRequestIdChars
                || HasControlChars(pushRequestId))
                return Error(200, id, -32602, "Invalid params: requestId must be 1-256 printable characters");
            if (pushDsl.Length > VoxMcpContract.MaxDslChars)
                return Error(200, id, -32602, "Invalid params: dsl exceeds bounds");

            string pushName = null;
            if (arguments.TryGetProperty("name", out JsonElement pushNameElement)
                && pushNameElement.ValueKind != JsonValueKind.Null)
            {
                if (pushNameElement.ValueKind != JsonValueKind.String)
                    return Error(200, id, -32602, "Invalid params: name must be a string");
                pushName = pushNameElement.GetString();
                if (pushName.Length > VoxMcpContract.MaxNameChars || HasControlChars(pushName))
                    return Error(200, id, -32602, "Invalid params: name exceeds bounds");
            }

            VoxMcpToolResult pushResult = server.PushModel(pushRequestId, pushDsl, pushName);
            return WriteToolResult(id, modern, pushResult.Json, pushResult.IsError);
        }

        if (toolName == ToolGetModel)
        {
            if (hasArguments && !HasOnlyArguments(arguments, false, false, false))
                return Error(200, id, -32602, "Invalid params: unexpected arguments");
            VoxMcpToolResult modelResult = server.GetCurrentModel();
            return WriteToolResult(id, modern, modelResult.Json, modelResult.IsError);
        }

        if (toolName == ToolGetModelStats)
        {
            if (hasArguments && !HasOnlyArguments(arguments, false, false, false))
                return Error(200, id, -32602, "Invalid params: unexpected arguments");
            VoxMcpToolResult statsResult = server.GetModelStats();
            return WriteToolResult(id, modern, statsResult.Json, statsResult.IsError);
        }

        if (toolName == ToolGetGeneratorKit)
        {
            if (hasArguments && !HasOnlyArguments(arguments, false, false, false))
                return Error(200, id, -32602, "Invalid params: unexpected arguments");
            VoxMcpToolResult kitResult = server.GetGeneratorKit();
            return WriteToolResult(id, modern, kitResult.Json, kitResult.IsError);
        }

        return Error(200, id, -32602, "Unknown tool");
    }

    static bool HasOnlyArguments(JsonElement arguments, bool allowRequestId, bool allowDsl, bool allowName)
    {
        foreach (JsonProperty property in arguments.EnumerateObject())
        {
            if ((allowRequestId && property.Name == "requestId")
                || (allowDsl && property.Name == "dsl")
                || (allowName && property.Name == "name"))
                continue;
            return false;
        }
        return true;
    }

    static bool HasControlChars(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c < 0x20 || c == 0x7F) return true;
        }
        return false;
    }

    static VoxMcpOutcome WriteToolResult(JsonElement? id, bool modern, string text, bool isError)
    {
        return Ok(id, w =>
        {
            w.WriteStartObject();
            if (modern) w.WriteString("resultType", "complete");
            w.WritePropertyName("content");
            w.WriteStartArray();
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", text);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteBoolean("isError", isError);
            if (modern) WriteServerMeta(w);
            w.WriteEndObject();
        });
    }

    static void WriteTools(Utf8JsonWriter w)
    {
        VoxMcpContract.WriteTools(w);
    }

    static void WriteCapabilities(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WritePropertyName("tools");
        w.WriteStartObject();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    static void WriteServerIdentity(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteString("name", VoxMcpServer.ServerName);
        w.WriteString("version", VoxMcpServer.ServerVersion);
        w.WriteEndObject();
    }

    static void WriteServerMeta(Utf8JsonWriter w)
    {
        w.WritePropertyName("_meta");
        w.WriteStartObject();
        w.WritePropertyName(MetaServerInfo);
        WriteServerIdentity(w);
        w.WriteEndObject();
    }

    static void WriteCacheFields(Utf8JsonWriter w)
    {
        w.WriteNumber("ttlMs", CacheTtlMs);
        w.WriteString("cacheScope", CacheScope);
    }

    static void WriteStringArray(Utf8JsonWriter w, string[] values)
    {
        w.WriteStartArray();
        for (int i = 0; i < values.Length; i++)
            w.WriteStringValue(values[i]);
        w.WriteEndArray();
    }

    static bool TryDecodeHeaderValue(string value, out string decoded)
    {
        const string prefix = "=?base64?";
        const string suffix = "?=";
        if (value.StartsWith(prefix, StringComparison.Ordinal) && value.EndsWith(suffix, StringComparison.Ordinal))
        {
            if (value.Length < prefix.Length + suffix.Length)
            {
                decoded = null;
                return false;
            }
            string encoded = value.Substring(prefix.Length, value.Length - prefix.Length - suffix.Length);
            try
            {
                decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                return true;
            }
            catch (FormatException)
            {
                decoded = null;
                return false;
            }
        }
        decoded = value;
        return true;
    }

    static VoxMcpOutcome Ok(JsonElement? id, Action<Utf8JsonWriter> writeResult)
    {
        byte[] bytes = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            WriteId(w, id);
            w.WritePropertyName("result");
            writeResult(w);
            w.WriteEndObject();
        });
        return new VoxMcpOutcome { Status = 200, Body = bytes };
    }

    static VoxMcpOutcome Error(int status, JsonElement? id, int code, string message, Action<Utf8JsonWriter> writeData = null)
    {
        byte[] bytes = WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            WriteId(w, id);
            w.WritePropertyName("error");
            w.WriteStartObject();
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            if (writeData != null)
            {
                w.WritePropertyName("data");
                writeData(w);
            }
            w.WriteEndObject();
            w.WriteEndObject();
        });
        return new VoxMcpOutcome { Status = status, Body = bytes };
    }

    static void WriteId(Utf8JsonWriter w, JsonElement? id)
    {
        if (id.HasValue)
            id.Value.WriteTo(w);
        else
            w.WriteNullValue();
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
}
