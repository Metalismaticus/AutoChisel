using System;
using System.Text.Json;

namespace AutomaticChiselling;

internal sealed class VoxMcpToolResult
{
    public bool IsError { get; set; }
    public string Json { get; set; }
}

internal static class VoxMcpContract
{
    public const string ServerName = "autochisel-vox";
    public const string ServerVersion = "1.2.0";
    public const string ModernProtocolVersion = "2026-07-28";
    public const string DefaultLegacyProtocolVersion = "2025-11-25";
    public const int MaxDslChars = 32 * 1024;
    public const int MaxRequestIdChars = 256;
    public const int MaxNameChars = 128;
    public const int MaxPendingPushes = 8;
    public const int PushTtlSeconds = 300;
    public const int ReplayCapacity = 1024;
    public const int MaxReportedIssues = 24;

    public const string ToolGetTask = "get_current_task";
    public const string ToolSubmitDsl = "submit_dsl";
    public const string ToolGetStatus = "get_status";
    public const string ToolPushModel = "push_model";
    public const string ToolGetModel = "get_current_model";
    public const string ToolGetModelStats = "get_model_stats";
    public const string ToolGetGeneratorKit = "get_generator_kit";

    public static readonly string[] LegacyProtocolVersions = { "2025-11-25", "2025-06-18", "2025-03-26" };
    public static readonly string[] SupportedProtocolVersions = { "2026-07-28", "2025-11-25", "2025-06-18", "2025-03-26" };

    public const string Instructions =
        "AutoChisel local modeling server. Call get_current_task to read the pending prompt and its requestId, then submit_dsl with that exact requestId and DSL. A stale or non-matching requestId is rejected. get_status reports connection, task and model state. push_model submits a validated DSL model without a task; it only queues behind explicit player acceptance and never changes the world. get_model_stats returns statistics of the current model; get_current_model returns its DSL only when the player allows model reading. get_generator_kit returns the read-only package guide for building a custom reusable generator ZIP (layout, limits, IShapeGenerator API, compile-ready example, visual style recipe and workflow) instead of a model DSL. When the player published an explicit generator request, get_generator_kit also contains generatorTask.prompt; treat it as the player's answer to the ask-first workflow and build the package from it without installing or executing anything. The mod validates DSL before preview.";

    public static void WriteTools(Utf8JsonWriter w)
    {
        w.WriteStartArray();

        WriteTool(w, ToolGetTask,
            "Get the current AutoChisel modeling task. Returns a JSON object with requestId and prompt, or null fields when no task is pending.",
            w2 => { });
        WriteTool(w, ToolSubmitDsl,
            "Submit DSL for the current AutoChisel task. Rejected unless requestId matches the pending task exactly. The server does not validate DSL; the mod validates before preview.",
            w2 =>
            {
                WriteStringProperty(w2, "requestId", "requestId returned by get_current_task");
                WriteStringProperty(w2, "dsl", "DSL text for the current task");
            }, true);
        WriteTool(w, ToolGetStatus,
            "Report whether the game transport is connected, pending task/model state, read permission and queued model pushes.",
            w2 => { });
        WriteTool(w, ToolPushModel,
            "Validate and queue a DSL model without an existing task. The model is applied only after explicit player acceptance; this never changes the world. requestId is a unique client id used to reject retries.",
            w2 =>
            {
                WriteStringProperty(w2, "requestId", "Unique client request id (1-256 characters) for replay protection");
                WriteStringProperty(w2, "dsl", "DSL text for the proposed model (up to 32768 characters)");
                WriteStringProperty(w2, "name", "Optional model name (up to 128 characters)");
            }, true);
        WriteTool(w, ToolGetModel,
            "Return the current DSL model and statistics when the player has allowed model reading; otherwise returns permission_denied.",
            w2 => { });
        WriteTool(w, ToolGetModelStats,
            "Return statistics of the current model, or available:false when no model is published. Does not return the model DSL.",
            w2 => { });
        WriteTool(w, ToolGetGeneratorKit,
            "Return the read-only generator package kit for building a custom reusable generator ZIP instead of a model DSL: ask-first workflow, flat layout, package limits, IShapeGenerator API, compile-ready example, visual style recipe and validation checks. If the player published a generator request, it is returned alongside the kit in generatorTask.prompt. Takes no arguments and changes nothing.",
            w2 => { });

        w.WriteEndArray();
    }

    static void WriteTool(Utf8JsonWriter w, string name, string description, Action<Utf8JsonWriter> writeProperties, bool hasRequired = false)
    {
        w.WriteStartObject();
        w.WriteString("name", name);
        w.WriteString("description", description);
        w.WritePropertyName("inputSchema");
        w.WriteStartObject();
        w.WriteString("type", "object");
        w.WritePropertyName("properties");
        w.WriteStartObject();
        writeProperties(w);
        w.WriteEndObject();
        if (hasRequired)
        {
            w.WritePropertyName("required");
            w.WriteStartArray();
            w.WriteStringValue("requestId");
            w.WriteStringValue("dsl");
            w.WriteEndArray();
        }
        w.WriteBoolean("additionalProperties", false);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    static void WriteStringProperty(Utf8JsonWriter w, string name, string description)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteString("type", "string");
        w.WriteString("description", description);
        w.WriteEndObject();
    }
}
