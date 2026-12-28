using System.Collections.Frozen;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Acp;
using AgentSdk.Hosting.Processes.Rpc;

namespace AgentSdk.Harness.Grok;

/// <summary>
/// ACP v1 connection adapter for Grok Build (<c>grok agent stdio</c>).
/// </summary>
/// <remarks>
/// Adapts Grok's ACP extensions: forking via <c>_x.ai/session/fork</c> (<c>sourceSessionId</c>/<c>sourceCwd</c>/<c>newCwd</c>
/// returning <c>newSessionId</c>) followed by <c>session/load</c> (required on <c>grok 1.0.116</c> before prompting),
/// unwrapping <c>use_tool</c> MCP calls via <c>rawInput.tool_name</c> while keeping permission classification as
/// <see cref="CanonicalToolKind.McpTool"/>, converting <c>_meta.usage.costUsdTicks</c> (<c>10^10</c> ticks/USD),
/// sending <c>_meta.reasoningEffort</c> on session open, and surfacing <c>_x.ai/session/setup</c> notifications as
/// <see cref="NoticeEvent"/> records.
/// </remarks>
public sealed class GrokHarnessConnection : AcpHarnessConnectionBase
{
    private const string DefaultJournalEpoch = "acp";
    private const string SetupNotificationMethod = "_x.ai/session/setup";
    private const string SetupNoticeCode = "grok.setup";

    private static readonly FrozenDictionary<string, CanonicalToolKind> s_toolKindMap =
        new Dictionary<string, CanonicalToolKind>(StringComparer.OrdinalIgnoreCase)
        {
            ["read"] = CanonicalToolKind.FileRead,
            ["read_file"] = CanonicalToolKind.FileRead,
            ["view_file"] = CanonicalToolKind.FileRead,
            ["list_dir"] = CanonicalToolKind.FileRead,
            ["list_files"] = CanonicalToolKind.FileRead,
            ["grep"] = CanonicalToolKind.FileSearch,
            ["grep_search"] = CanonicalToolKind.FileSearch,
            ["glob"] = CanonicalToolKind.FileSearch,
            ["find_by_name"] = CanonicalToolKind.FileSearch,
            ["find_files"] = CanonicalToolKind.FileSearch,
            ["search_files"] = CanonicalToolKind.FileSearch,
            ["write"] = CanonicalToolKind.FileWrite,
            ["write_file"] = CanonicalToolKind.FileWrite,
            ["create_file"] = CanonicalToolKind.FileWrite,
            ["edit"] = CanonicalToolKind.FileWrite,
            ["edit_file"] = CanonicalToolKind.FileWrite,
            ["delete_file"] = CanonicalToolKind.FileWrite,
            ["replace_in_file"] = CanonicalToolKind.FileWrite,
            ["search_replace"] = CanonicalToolKind.FileWrite,
            ["apply_patch"] = CanonicalToolKind.FileWrite,
            ["notebookedit"] = CanonicalToolKind.FileWrite,
            ["bash"] = CanonicalToolKind.ShellExec,
            ["shell"] = CanonicalToolKind.ShellExec,
            ["exec"] = CanonicalToolKind.ShellExec,
            ["execute"] = CanonicalToolKind.ShellExec,
            ["run_command"] = CanonicalToolKind.ShellExec,
            ["run_shell"] = CanonicalToolKind.ShellExec,
            ["run_terminal_command"] = CanonicalToolKind.ShellExec,
            ["terminal"] = CanonicalToolKind.ShellExec,
            ["use_tool"] = CanonicalToolKind.McpTool,
            ["search_tool"] = CanonicalToolKind.ToolDiscovery,
            ["web_fetch"] = CanonicalToolKind.WebFetch,
            ["webfetch"] = CanonicalToolKind.WebFetch,
            ["x_thread_fetch"] = CanonicalToolKind.WebFetch,
            ["web_search"] = CanonicalToolKind.WebSearch,
            ["websearch"] = CanonicalToolKind.WebSearch,
            ["x_keyword_search"] = CanonicalToolKind.WebSearch,
            ["x_semantic_search"] = CanonicalToolKind.WebSearch,
            ["x_user_search"] = CanonicalToolKind.WebSearch,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="GrokHarnessConnection"/> class.
    /// </summary>
    /// <param name="spec">The validated session start specification.</param>
    /// <param name="rpc">The JSON-RPC 2.0 connection bound to process stdin.</param>
    /// <param name="permissionCallback">The runtime permission evaluator.</param>
    /// <param name="staticCapabilities">Baseline static capabilities reported by the driver.</param>
    /// <param name="timeProvider">Optional time provider for deterministic timestamps.</param>
    public GrokHarnessConnection(
        HarnessStartSpec spec,
        JsonRpcConnection rpc,
        IRuntimePermissionCallback permissionCallback,
        AgentCapabilities staticCapabilities,
        TimeProvider? timeProvider = null)
        : base(spec, rpc, permissionCallback, staticCapabilities, timeProvider)
    {
    }

    /// <inheritdoc />
    protected override string ForkRpcMethod => "_x.ai/session/fork";

    /// <inheritdoc />
    // Live-verified on grok 1.0.116: prompting immediately after _x.ai/session/fork fails with -32602 until session/load runs.
    protected override bool RequiresPostForkSessionLoad => true;

    /// <inheritdoc />
    protected override void WriteForkSessionParams(Utf8JsonWriter writer, HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(spec);

        // Verified against grok 1.0.116: _x.ai/session/fork requires sourceSessionId, sourceCwd, and newCwd.
        writer.WriteStartObject();
        if (!string.IsNullOrWhiteSpace(spec.SourceVendorSessionId))
        {
            writer.WriteString("sourceSessionId"u8, spec.SourceVendorSessionId);
        }

        writer.WriteString("sourceCwd"u8, spec.WorkingDirectory);
        writer.WriteString("newCwd"u8, spec.WorkingDirectory);
        writer.WriteEndObject();
    }

    /// <inheritdoc />
    protected override string? ExtractOpenedSessionId(JsonElement result) =>
        result.ValueKind == JsonValueKind.Object
            ? GetStringProperty(result, "newSessionId"u8) ?? GetStringProperty(result, "sessionId"u8)
            : null;

    /// <inheritdoc />
    protected override string? ExtractToolCallName(JsonElement toolCall)
    {
        if (toolCall.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // Grok MCP calls arrive as use_tool with the real MCP tool name in rawInput.tool_name.
        string? xaiToolName = GetXaiToolProperty(toolCall, "name"u8);
        if (string.Equals(xaiToolName, "use_tool", StringComparison.OrdinalIgnoreCase)
            && toolCall.TryGetProperty("rawInput"u8, out JsonElement rawInput)
            && rawInput.ValueKind == JsonValueKind.Object)
        {
            string? mcpToolName = GetStringProperty(rawInput, "tool_name"u8);
            if (!string.IsNullOrWhiteSpace(mcpToolName))
            {
                return mcpToolName;
            }
        }

        return xaiToolName ?? base.ExtractToolCallName(toolCall);
    }

    /// <inheritdoc />
    protected override CanonicalToolKind ClassifyPermissionToolCall(JsonElement toolCall, string rawToolName)
    {
        string? xaiToolName = GetXaiToolProperty(toolCall, "name"u8);
        if (string.Equals(xaiToolName, "use_tool", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.McpTool;
        }

        if (string.Equals(xaiToolName, "search_tool", StringComparison.OrdinalIgnoreCase)
            || string.Equals(GetXaiToolProperty(toolCall, "kind"u8), "search_tool", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.ToolDiscovery;
        }

        return base.ClassifyPermissionToolCall(toolCall, rawToolName);
    }

    /// <inheritdoc />
    protected override IReadOnlyList<KeyValuePair<string, string>> GetInitialSessionConfigOptions(HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        // Prevents Grok's campaign-driven session/new default (such as grok-4.7) from hijacking --model.
        return string.IsNullOrWhiteSpace(spec.Model)
            ? []
            : [new KeyValuePair<string, string>("model", spec.Model)];
    }

    /// <summary>
    /// Maps a canonical <see cref="ReasoningEffort"/> level to Grok's ACP reasoning effort value.
    /// </summary>
    /// <param name="effort">The canonical reasoning effort level.</param>
    /// <returns>The wire value (<c>low</c>, <c>medium</c>, <c>high</c>, or <c>xhigh</c>).</returns>
    public static string MapReasoningEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.ExtraHigh => "xhigh",
        _ => throw new ArgumentOutOfRangeException(nameof(effort), effort, "Unsupported reasoning effort level."),
    };

    /// <inheritdoc />
    protected override void WriteSessionOpenMeta(Utf8JsonWriter writer, HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(spec);

        if (spec.Effort is not { } effort)
        {
            return;
        }

        writer.WritePropertyName("_meta"u8);
        writer.WriteStartObject();
        writer.WriteString("reasoningEffort"u8, MapReasoningEffort(effort));
        writer.WriteEndObject();
    }

    /// <inheritdoc />
    protected override AgentCapabilities NegotiateCapabilities(JsonElement initializeResult)
    {
        AgentCapabilities negotiated = base.NegotiateCapabilities(initializeResult);
        // Grok supports session forking via _x.ai/session/fork even though sessionCapabilities omits "fork".
        return negotiated with { SupportsFork = true };
    }

    /// <inheritdoc />
    protected override bool TryExtractProviderEvents(
        string method,
        JsonElement parameters,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);

        if (!string.Equals(method, SetupNotificationMethod, StringComparison.Ordinal))
        {
            return false;
        }

        string message = BuildSetupMessage(parameters);
        string? dataJson = parameters.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? null
            : parameters.GetRawText();

        events.Add(new NoticeEvent
        {
            SessionId = Spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = Spec.AgentEpoch,
            SourceLine = sourceLine,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = TimeProvider.GetUtcNow(),
            EventId = NextEventId(sourceLine, events.Count),
            Level = "info",
            Code = SetupNoticeCode,
            Message = message,
            DataJson = dataJson,
        });

        return true;
    }

    /// <inheritdoc />
    protected override CanonicalToolKind MapCanonicalToolKind(string rawToolName)
    {
        if (string.IsNullOrWhiteSpace(rawToolName))
        {
            return CanonicalToolKind.Unknown;
        }

        if (rawToolName.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase)
            || rawToolName.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase)
            || rawToolName.StartsWith("mcp.", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.McpTool;
        }

        return s_toolKindMap.TryGetValue(rawToolName, out CanonicalToolKind kind)
            ? kind
            : base.MapCanonicalToolKind(rawToolName);
    }

    private static string BuildSetupMessage(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return "Grok session setup update.";
        }

        string? message = GetStringProperty(parameters, "message"u8)
            ?? GetStringProperty(parameters, "detail"u8);
        if (!string.IsNullOrWhiteSpace(message))
        {
            return message;
        }

        string? step = GetStringProperty(parameters, "step"u8);
        string? status = GetStringProperty(parameters, "status"u8)
            ?? GetStringProperty(parameters, "state"u8)
            ?? GetStringProperty(parameters, "phase"u8);

        if (!string.IsNullOrWhiteSpace(step) && !string.IsNullOrWhiteSpace(status))
        {
            return $"Grok session setup step '{step}': {status}.";
        }

        if (!string.IsNullOrWhiteSpace(step))
        {
            return $"Grok session setup step '{step}'.";
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            return $"Grok session setup: {status}.";
        }

        return "Grok session setup update.";
    }

    private static string? GetXaiToolProperty(JsonElement toolCall, ReadOnlySpan<byte> propertyName)
    {
        if (toolCall.ValueKind == JsonValueKind.Object
            && toolCall.TryGetProperty("_meta"u8, out JsonElement meta)
            && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("x.ai/tool"u8, out JsonElement xaiTool)
            && xaiTool.ValueKind == JsonValueKind.Object)
        {
            return GetStringProperty(xaiTool, propertyName);
        }

        return null;
    }

    private static string? GetStringProperty(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
