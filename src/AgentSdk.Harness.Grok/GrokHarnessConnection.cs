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
    private const string SessionNotificationMethod = "_x.ai/session_notification";
    private const string SessionUpdateMethod = "_x.ai/session/update";
    private const string TaskBackgroundedMethod = "_x.ai/task_backgrounded";
    private const string TaskCompletedMethod = "_x.ai/task_completed";
    private const string PromptCompleteMethod = "_x.ai/session/prompt_complete";
    private const int MaxCompletedAutonomousPromptIds = 64;

    private static readonly string[] s_syntheticPromptPrefixes =
    [
        "task-completed-",
        "subagent-completed-",
        "notifications-",
        "workflow-completed-",
        "scheduler-fired-",
        "parent-agent-message-",
        "parent-message-",
        "goal-summary-",
        "goal-classifier-nudge-",
        "plan-resume-",
    ];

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

    private readonly Dictionary<string, BackgroundTaskInfo> _runningTerminalTasks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BackgroundTaskInfo> _runningSubagents = new(StringComparer.Ordinal);
    private readonly Queue<string> _completedAutonomousPromptIdOrder = new();
    private readonly HashSet<string> _completedAutonomousPromptIds = new(StringComparer.Ordinal);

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
    protected override bool HasActiveBackgroundWork => _runningTerminalTasks.Count > 0 || _runningSubagents.Count > 0;

    /// <inheritdoc />
    protected override bool SupportsAutonomousTurnBoundaries => true;

    /// <inheritdoc />
    protected override void OnConnectionClosed()
    {
        _runningTerminalTasks.Clear();
        _runningSubagents.Clear();
        _completedAutonomousPromptIdOrder.Clear();
        _completedAutonomousPromptIds.Clear();
        base.OnConnectionClosed();
    }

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

        if (string.Equals(method, SetupNotificationMethod, StringComparison.Ordinal))
        {
            EmitNotice(events, sourceLine, readAtUtc, "info", SetupNoticeCode, BuildSetupMessage(parameters), parameters);
            return true;
        }

        if (IsForeignSession(parameters))
        {
            return false;
        }

        if (string.Equals(method, SessionNotificationMethod, StringComparison.Ordinal)
            || string.Equals(method, SessionUpdateMethod, StringComparison.Ordinal))
        {
            return TryHandleSessionNotification(parameters, sourceLine, readAtUtc, events);
        }

        if (string.Equals(method, TaskBackgroundedMethod, StringComparison.Ordinal))
        {
            return TryHandleTaskBackgrounded(parameters, sourceLine, readAtUtc, events);
        }

        if (string.Equals(method, TaskCompletedMethod, StringComparison.Ordinal))
        {
            return TryHandleTaskCompleted(parameters, sourceLine, readAtUtc, events);
        }

        if (string.Equals(method, PromptCompleteMethod, StringComparison.Ordinal))
        {
            return TryHandlePromptComplete(parameters, sourceLine, readAtUtc, events);
        }

        return false;
    }

    private bool TryHandleSessionNotification(
        JsonElement parameters,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        JsonElement payload = parameters.TryGetProperty("update"u8, out JsonElement update) && update.ValueKind == JsonValueKind.Object
            ? update
            : parameters;

        string? kind = GetStringProperty(payload, "sessionUpdate"u8)
            ?? GetStringProperty(payload, "type"u8);

        return kind switch
        {
            "background_tasks" => TryHandleBackgroundTasksSnapshot(payload, sourceLine, readAtUtc, events),
            "task_backgrounded" => TryHandleTaskBackgrounded(payload, sourceLine, readAtUtc, events),
            "task_completed" => TryHandleTaskCompleted(payload, sourceLine, readAtUtc, events),
            "subagent_spawned" => TryHandleSubagentSpawned(payload, sourceLine, readAtUtc, events),
            "subagent_progress" => false,
            "subagent_finished" => TryHandleSubagentFinished(payload, sourceLine, readAtUtc, events),
            "turn_completed" => TryHandleTurnCompleted(payload, sourceLine, readAtUtc, events),
            _ => false,
        };
    }

    private bool TryHandleBackgroundTasksSnapshot(
        JsonElement payload,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        _runningTerminalTasks.Clear();

        if (payload.TryGetProperty("tasks"u8, out JsonElement tasks) && tasks.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in tasks.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? status = GetStringProperty(item, "status"u8);
                if (!string.Equals(status, "running", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryBuildTerminalTaskInfo(item, readAtUtc) is { } info)
                {
                    _runningTerminalTasks[info.TaskId] = info;
                }
            }
        }

        if (payload.TryGetProperty("truncated"u8, out JsonElement truncated) && truncated.ValueKind == JsonValueKind.True)
        {
            EmitNotice(
                events,
                sourceLine,
                readAtUtc,
                "warning",
                "grok.background_tasks.truncated",
                "Grok background task list was truncated.",
                payload);
        }

        EmitBackgroundTasksChanged(events, sourceLine, readAtUtc);
        return true;
    }

    private bool TryHandleTaskBackgrounded(
        JsonElement payload,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        JsonElement taskObj = ExtractTaskSnapshot(payload);
        BackgroundTaskInfo? info = TryBuildTerminalTaskInfo(taskObj, readAtUtc);
        if (info is null)
        {
            return false;
        }

        _runningTerminalTasks[info.TaskId] = info;
        EmitNotice(
            events,
            sourceLine,
            readAtUtc,
            "info",
            "grok.task_backgrounded",
            $"Background {info.Kind ?? "task"} '{info.TaskId}' started.",
            payload);
        EmitBackgroundTasksChanged(events, sourceLine, readAtUtc);
        return true;
    }

    private bool TryHandleTaskCompleted(
        JsonElement payload,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        JsonElement taskObj = ExtractTaskSnapshot(payload);
        string? taskId = GetStringProperty(taskObj, "task_id"u8)
            ?? GetStringProperty(taskObj, "id"u8)
            ?? GetStringProperty(payload, "task_id"u8)
            ?? GetStringProperty(payload, "id"u8);
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return false;
        }

        _runningTerminalTasks.Remove(taskId);
        EmitNotice(
            events,
            sourceLine,
            readAtUtc,
            "info",
            "grok.task_completed",
            $"Background task '{taskId}' completed.",
            payload);
        EmitBackgroundTasksChanged(events, sourceLine, readAtUtc);
        return true;
    }

    private bool TryHandleSubagentSpawned(
        JsonElement payload,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        string? subagentId = GetStringProperty(payload, "subagent_id"u8)
            ?? GetStringProperty(payload, "child_session_id"u8)
            ?? GetStringProperty(payload, "id"u8);
        if (string.IsNullOrWhiteSpace(subagentId))
        {
            return false;
        }

        string? description = GetStringProperty(payload, "description"u8)
            ?? GetStringProperty(payload, "task"u8)
            ?? GetStringProperty(payload, "prompt"u8)
            ?? GetStringProperty(payload, "label"u8)
            ?? GetStringProperty(payload, "title"u8)
            ?? GetStringProperty(payload, "agent_type"u8);

        _runningSubagents[subagentId] = new BackgroundTaskInfo
        {
            TaskId = subagentId,
            Status = BackgroundTaskStatus.Running,
            Kind = "subagent",
            Description = description,
            ToolUseId = GetStringProperty(payload, "tool_use_id"u8)
                ?? GetStringProperty(payload, "toolCallId"u8)
                ?? GetStringProperty(payload, "call_id"u8),
            StartedAtUtc = TryParseTimestamp(payload, "started_at"u8) ?? readAtUtc,
        };

        EmitNotice(
            events,
            sourceLine,
            readAtUtc,
            "info",
            "grok.subagent_spawned",
            $"Subagent '{subagentId}' spawned.",
            payload);
        EmitBackgroundTasksChanged(events, sourceLine, readAtUtc);
        return true;
    }

    private bool TryHandleSubagentFinished(
        JsonElement payload,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        string? subagentId = GetStringProperty(payload, "subagent_id"u8)
            ?? GetStringProperty(payload, "child_session_id"u8)
            ?? GetStringProperty(payload, "id"u8);
        if (string.IsNullOrWhiteSpace(subagentId))
        {
            return false;
        }

        _runningSubagents.Remove(subagentId);
        EmitNotice(
            events,
            sourceLine,
            readAtUtc,
            "info",
            "grok.subagent_finished",
            $"Subagent '{subagentId}' finished.",
            payload);
        EmitBackgroundTasksChanged(events, sourceLine, readAtUtc);
        return true;
    }

    private bool TryHandleTurnCompleted(
        JsonElement payload,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        if (HasActiveUserPrompt)
        {
            return false;
        }

        string? promptId = GetStringProperty(payload, "prompt_id"u8)
            ?? GetStringProperty(payload, "promptId"u8);
        if ((!IsSyntheticPromptId(promptId) && !HasActiveAutonomousTurn)
            || !TryRecordAutonomousPromptCompleted(promptId))
        {
            return false;
        }

        (string? errorMessage, string? errorKind) = ExtractErrorInfo(payload);
        long? elapsedMs = GetOptionalInt64(payload, "elapsed_ms"u8)
            ?? GetOptionalInt64(payload, "duration_ms"u8)
            ?? GetOptionalInt64(payload, "durationMs"u8);
        string? stopReason = GetStringProperty(payload, "stop_reason"u8)
            ?? GetStringProperty(payload, "stopReason"u8);

        CompleteAutonomousTurn(sourceLine, readAtUtc, events, stopReason, payload, elapsedMs, errorMessage, errorKind);
        return true;
    }

    private bool TryHandlePromptComplete(
        JsonElement parameters,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        IList<AgentEvent> events)
    {
        if (parameters.ValueKind != JsonValueKind.Object || HasActiveUserPrompt)
        {
            return false;
        }

        string? promptId = GetStringProperty(parameters, "promptId"u8)
            ?? GetStringProperty(parameters, "prompt_id"u8);
        if (!IsSyntheticPromptId(promptId) || !TryRecordAutonomousPromptCompleted(promptId))
        {
            return false;
        }

        bool hasAgentResult = parameters.TryGetProperty("agentResult"u8, out JsonElement agentResult)
            && agentResult.ValueKind == JsonValueKind.Object;
        JsonElement usageContainer = hasAgentResult ? agentResult : parameters;
        (string? errorMessage, string? errorKind) = ExtractErrorInfo(usageContainer);
        if (errorMessage is null && errorKind is null && hasAgentResult)
        {
            (errorMessage, errorKind) = ExtractErrorInfo(parameters);
        }

        long? elapsedMs = GetOptionalInt64(usageContainer, "elapsed_ms"u8)
            ?? GetOptionalInt64(usageContainer, "duration_ms"u8)
            ?? GetOptionalInt64(usageContainer, "durationMs"u8)
            ?? GetOptionalInt64(parameters, "elapsed_ms"u8)
            ?? GetOptionalInt64(parameters, "duration_ms"u8)
            ?? GetOptionalInt64(parameters, "durationMs"u8);
        string? stopReason = GetStringProperty(parameters, "stopReason"u8)
            ?? GetStringProperty(parameters, "stop_reason"u8);

        CompleteAutonomousTurn(sourceLine, readAtUtc, events, stopReason, usageContainer, elapsedMs, errorMessage, errorKind);
        return true;
    }

    private void EmitBackgroundTasksChanged(IList<AgentEvent> events, ulong sourceLine, DateTimeOffset readAtUtc)
    {
        List<BackgroundTaskInfo> combined = new(_runningTerminalTasks.Count + _runningSubagents.Count);
        combined.AddRange(_runningTerminalTasks.Values);
        combined.AddRange(_runningSubagents.Values);
        combined.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.TaskId, right.TaskId));

        events.Add(new BackgroundTasksChangedEvent
        {
            SessionId = Spec.SessionId,
            JournalEpoch = DefaultJournalEpoch,
            AgentEpoch = Spec.AgentEpoch,
            SourceLine = sourceLine,
            SourceTimestampUtc = readAtUtc,
            PublishedAtUtc = TimeProvider.GetUtcNow(),
            EventId = NextEventId(sourceLine, events.Count),
            ActiveTasks = combined,
        });
    }

    private void EmitNotice(
        IList<AgentEvent> events,
        ulong sourceLine,
        DateTimeOffset readAtUtc,
        string level,
        string code,
        string message,
        JsonElement parameters)
    {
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
            Level = level,
            Code = code,
            Message = message,
            DataJson = dataJson,
        });
    }

    private bool IsForeignSession(JsonElement parameters)
    {
        if (!HasOpenedSession || string.IsNullOrWhiteSpace(VendorSessionId) || parameters.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string? frameSessionId = GetStringProperty(parameters, "sessionId"u8)
            ?? GetStringProperty(parameters, "session_id"u8);
        return !string.IsNullOrWhiteSpace(frameSessionId)
            && !string.Equals(frameSessionId, VendorSessionId, StringComparison.Ordinal);
    }

    private bool TryRecordAutonomousPromptCompleted(string? promptId)
    {
        if (string.IsNullOrWhiteSpace(promptId))
        {
            return HasActiveAutonomousTurn;
        }

        if (!_completedAutonomousPromptIds.Add(promptId))
        {
            return false;
        }

        _completedAutonomousPromptIdOrder.Enqueue(promptId);
        while (_completedAutonomousPromptIdOrder.Count > MaxCompletedAutonomousPromptIds)
        {
            string evicted = _completedAutonomousPromptIdOrder.Dequeue();
            _completedAutonomousPromptIds.Remove(evicted);
        }

        return true;
    }

    private static bool IsSyntheticPromptId(string? promptId)
    {
        if (string.IsNullOrWhiteSpace(promptId))
        {
            return false;
        }

        foreach (string prefix in s_syntheticPromptPrefixes)
        {
            if (promptId.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static JsonElement ExtractTaskSnapshot(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object
        && payload.TryGetProperty("task_snapshot"u8, out JsonElement snapshot)
        && snapshot.ValueKind == JsonValueKind.Object
            ? snapshot
            : payload;

    private static BackgroundTaskInfo? TryBuildTerminalTaskInfo(JsonElement taskObj, DateTimeOffset defaultStartedAtUtc)
    {
        if (taskObj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? taskId = GetStringProperty(taskObj, "task_id"u8) ?? GetStringProperty(taskObj, "id"u8);
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return null;
        }

        string? monitorDescription = GetStringProperty(taskObj, "monitor_description"u8);
        string kind = !string.IsNullOrWhiteSpace(monitorDescription)
            ? "monitor"
            : GetStringProperty(taskObj, "kind"u8) ?? "bash";

        string? description = monitorDescription
            ?? GetStringProperty(taskObj, "description"u8)
            ?? GetStringProperty(taskObj, "command"u8)
            ?? GetStringProperty(taskObj, "label"u8)
            ?? GetStringProperty(taskObj, "title"u8);

        return new BackgroundTaskInfo
        {
            TaskId = taskId,
            Status = BackgroundTaskStatus.Running,
            Kind = kind,
            Description = description,
            ToolUseId = GetStringProperty(taskObj, "tool_use_id"u8)
                ?? GetStringProperty(taskObj, "toolCallId"u8)
                ?? GetStringProperty(taskObj, "call_id"u8),
            StartedAtUtc = TryParseTimestamp(taskObj, "started_at"u8) ?? defaultStartedAtUtc,
        };
    }

    private static (string? ErrorMessage, string? ErrorKind) ExtractErrorInfo(JsonElement container)
    {
        if (container.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        string? errorKind = GetStringProperty(container, "error_kind"u8)
            ?? GetStringProperty(container, "errorKind"u8);
        string? errorMessage = GetStringProperty(container, "error_message"u8)
            ?? GetStringProperty(container, "errorMessage"u8);

        if (container.TryGetProperty("error"u8, out JsonElement error))
        {
            if (error.ValueKind == JsonValueKind.String)
            {
                errorMessage ??= error.GetString();
            }
            else if (error.ValueKind == JsonValueKind.Object)
            {
                errorMessage ??= GetStringProperty(error, "message"u8);
                errorKind ??= GetStringProperty(error, "kind"u8) ?? GetStringProperty(error, "code"u8);
            }
        }

        return (errorMessage, errorKind);
    }

    private static long? GetOptionalInt64(JsonElement obj, ReadOnlySpan<byte> propertyName) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(propertyName, out JsonElement value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out long parsed)
            ? parsed
            : null;

    private static DateTimeOffset? TryParseTimestamp(JsonElement obj, ReadOnlySpan<byte> propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out DateTimeOffset dto))
        {
            return dto.ToUniversalTime();
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long unixMs))
        {
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        return null;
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
