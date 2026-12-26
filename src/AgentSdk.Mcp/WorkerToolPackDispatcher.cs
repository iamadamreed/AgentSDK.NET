using System.Buffers;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Security;
using ModelContextProtocol.Protocol;

namespace AgentSdk.Mcp;

internal static class WorkerToolPackDispatcher
{
    private const string YieldWaitSuffix = "End turn cleanly now.";
    private const string EmptyObjectSchema = """{"additionalProperties":false,"properties":{},"type":"object"}""";

    private const string BroadcastStatusSchema =
        """{"additionalProperties":false,"properties":{"progressPct":{"maximum":100,"minimum":0,"type":"integer"},"status":{"type":"string"},"summary":{"type":"string"}},"required":["status","summary"],"type":"object"}""";

    private const string SendMessageSchema =
        """{"additionalProperties":false,"properties":{"content":{"type":"string"},"to":{"type":"string"},"urgent":{"default":false,"type":"boolean"}},"required":["to","content"],"type":"object"}""";

    private const string SpawnSubagentSchema =
        """{"additionalProperties":false,"properties":{"agent":{"type":"string"},"artifactRefs":{"items":{"type":"string"},"type":"array"},"branch":{"type":"string"},"brief":{"type":"string"}},"required":["agent","brief"],"type":"object"}""";

    private const string ForkSubagentSchema =
        """{"additionalProperties":false,"properties":{"branchName":{"type":"string"},"taskPrompt":{"type":"string"}},"required":["branchName","taskPrompt"],"type":"object"}""";

    private const string SpawnParallelSchema =
        """{"additionalProperties":false,"properties":{"joinPolicy":{"enum":["all","quorum"],"type":"string"},"quorum":{"type":"integer"},"tasks":{"items":{"additionalProperties":false,"properties":{"agent":{"type":"string"},"artifactRefs":{"items":{"type":"string"},"type":"array"},"brief":{"type":"string"},"fork":{"default":false,"type":"boolean"}},"required":["agent","brief"],"type":"object"},"type":"array"}},"required":["tasks","joinPolicy"],"type":"object"}""";

    private const string AwaitSubagentsSchema =
        """{"additionalProperties":false,"properties":{"childIds":{"items":{"type":"string"},"type":"array"}},"required":["childIds"],"type":"object"}""";

    private const string AskHumanSchema =
        """{"additionalProperties":false,"properties":{"allowFreeText":{"default":true,"type":"boolean"},"options":{"items":{"additionalProperties":false,"properties":{"description":{"type":"string"},"id":{"type":"string"},"label":{"type":"string"}},"required":["id","label"],"type":"object"},"type":"array"},"question":{"type":"string"}},"required":["question"],"type":"object"}""";

    private const string SubmitPlanSchema =
        """{"additionalProperties":false,"properties":{"planMarkdown":{"type":"string"},"taskDagJson":{"type":"string"},"title":{"type":"string"}},"required":["title","planMarkdown"],"type":"object"}""";

    private const string RequestApprovalSchema =
        """{"additionalProperties":false,"properties":{"action":{"type":"string"},"detailsJson":{"type":"string"}},"required":["action","detailsJson"],"type":"object"}""";

    private const string ChooseTransitionSchema =
        """{"additionalProperties":false,"properties":{"payloadJson":{"type":"string"},"transitionEvent":{"type":"string"}},"required":["transitionEvent"],"type":"object"}""";

    private const string WriteArtifactSchema =
        """{"additionalProperties":false,"properties":{"content":{"type":"string"},"contentType":{"type":"string"},"name":{"type":"string"}},"required":["name","contentType","content"],"type":"object"}""";

    private const string ReadArtifactSchema =
        """{"additionalProperties":false,"properties":{"name":{"type":"string"}},"required":["name"],"type":"object"}""";

    // Pre-parsed canonical built-in tool descriptors cached once per process.
    private static readonly Tool[] s_collaborationTools =
    [
        CreateTool("broadcast_status", "Publishes a latest-value status snapshot for this session.", BroadcastStatusSchema),
        CreateTool("read_inbox", "Drains unread governed messages delivered to this session.", EmptyObjectSchema),
        CreateTool("send_message", "Routes a governed message to another session or agent.", SendMessageSchema),
    ];

    private static readonly Tool[] s_subagentTools =
    [
        CreateTool("await_subagents", "Records a durable wait for child subagents and yields cleanly.", AwaitSubagentsSchema),
        CreateTool("fork_subagent", "Forks the current session onto a new isolated branch.", ForkSubagentSchema),
        CreateTool("spawn_parallel", "Enqueues multiple child subagents concurrently.", SpawnParallelSchema),
        CreateTool("spawn_subagent", "Creates a fresh child subagent session for an agent package.", SpawnSubagentSchema),
    ];

    private static readonly Tool[] s_humanGateTools =
    [
        CreateTool("ask_human", "Asks a human responder a question and yields cleanly.", AskHumanSchema),
        CreateTool("submit_plan", "Stores a plan artifact, requests approval, and yields cleanly.", SubmitPlanSchema),
        CreateTool("request_approval", "Requests human approval for a sensitive action and yields cleanly.", RequestApprovalSchema),
    ];

    private static readonly Tool[] s_statechartTools =
    [
        CreateTool("choose_transition", "Evaluates a guarded statechart transition synchronously.", ChooseTransitionSchema),
    ];

    private static readonly Tool[] s_artifactTools =
    [
        CreateTool("write_artifact", "Persists a named handoff artifact in the current run scope.", WriteArtifactSchema),
        CreateTool("read_artifact", "Reads a named artifact from the current run scope.", ReadArtifactSchema),
        CreateTool("list_artifacts", "Lists all artifacts stored in the current run scope.", EmptyObjectSchema),
    ];

    private static readonly Tool[] s_diagnosticsTools =
    [
        CreateTool("mcp_status", "Returns a diagnostics snapshot of MCP server status and registered upstreams.", EmptyObjectSchema),
    ];

    public static ListToolsResult BuildListToolsResult(
        HashSet<string> packs,
        Dictionary<string, ICustomMcpTool> customTools)
    {
        List<Tool> tools = [];

        if (packs.Contains(WorkerMcpServer.CollaborationPack))
        {
            tools.AddRange(s_collaborationTools);
        }

        if (packs.Contains(WorkerMcpServer.SubagentsPack))
        {
            tools.AddRange(s_subagentTools);
        }

        if (packs.Contains(WorkerMcpServer.HumanGatesPack))
        {
            tools.AddRange(s_humanGateTools);
        }

        if (packs.Contains(WorkerMcpServer.StatechartPack))
        {
            tools.AddRange(s_statechartTools);
        }

        if (packs.Contains(WorkerMcpServer.ArtifactsPack))
        {
            tools.AddRange(s_artifactTools);
        }

        if (packs.Contains(WorkerMcpServer.DiagnosticsPack))
        {
            tools.AddRange(s_diagnosticsTools);
        }

        if (packs.Contains(WorkerMcpServer.CustomPack))
        {
            foreach (ICustomMcpTool tool in customTools.Values)
            {
                tools.Add(CreateTool(tool.Name, tool.Description, tool.InputSchemaJson));
            }
        }

        tools.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return new ListToolsResult { Tools = tools };
    }

    public static async Task<McpToolCallResult?> ExecuteAuthorizedToolAsync(
        SessionCapabilityRegistration registration,
        HashSet<string> packs,
        Dictionary<string, ICustomMcpTool> customTools,
        string toolName,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        IArtifactStore? defaultArtifactStore,
        ICollaborationBusHandler? defaultCollaborationHandler,
        ISubagentBusHandler? defaultSubagentHandler,
        IHumanGateBusHandler? defaultHumanGateHandler,
        IStatechartDecisionHandler? defaultStatechartHandler,
        Func<McpStatusSnapshot> getStatus,
        CancellationToken ct)
    {
        try
        {
            return toolName switch
            {
                "broadcast_status" when packs.Contains(WorkerMcpServer.CollaborationPack) =>
                    await ExecuteBroadcastStatusAsync(registration, defaultCollaborationHandler, arguments, ct).ConfigureAwait(false),
                "read_inbox" when packs.Contains(WorkerMcpServer.CollaborationPack) =>
                    await ExecuteReadInboxAsync(registration, defaultCollaborationHandler, ct).ConfigureAwait(false),
                "send_message" when packs.Contains(WorkerMcpServer.CollaborationPack) =>
                    await ExecuteSendMessageAsync(registration, defaultCollaborationHandler, arguments, ct).ConfigureAwait(false),
                "spawn_subagent" when packs.Contains(WorkerMcpServer.SubagentsPack) =>
                    await ExecuteSpawnSubagentAsync(registration, defaultSubagentHandler, arguments, ct).ConfigureAwait(false),
                "fork_subagent" when packs.Contains(WorkerMcpServer.SubagentsPack) =>
                    await ExecuteForkSubagentAsync(registration, defaultSubagentHandler, arguments, ct).ConfigureAwait(false),
                "spawn_parallel" when packs.Contains(WorkerMcpServer.SubagentsPack) =>
                    await ExecuteSpawnParallelAsync(registration, defaultSubagentHandler, arguments, ct).ConfigureAwait(false),
                "await_subagents" when packs.Contains(WorkerMcpServer.SubagentsPack) =>
                    await ExecuteAwaitSubagentsAsync(registration, defaultSubagentHandler, arguments, ct).ConfigureAwait(false),
                "ask_human" when packs.Contains(WorkerMcpServer.HumanGatesPack) =>
                    await ExecuteAskHumanAsync(registration, defaultHumanGateHandler, arguments, ct).ConfigureAwait(false),
                "submit_plan" when packs.Contains(WorkerMcpServer.HumanGatesPack) =>
                    await ExecuteSubmitPlanAsync(registration, defaultHumanGateHandler, defaultArtifactStore, arguments, ct).ConfigureAwait(false),
                "request_approval" when packs.Contains(WorkerMcpServer.HumanGatesPack) =>
                    await ExecuteRequestApprovalAsync(registration, defaultHumanGateHandler, arguments, ct).ConfigureAwait(false),
                "choose_transition" when packs.Contains(WorkerMcpServer.StatechartPack) =>
                    await ExecuteChooseTransitionAsync(registration, defaultStatechartHandler, arguments, ct).ConfigureAwait(false),
                "write_artifact" when packs.Contains(WorkerMcpServer.ArtifactsPack) =>
                    await ExecuteWriteArtifactAsync(registration, defaultArtifactStore, arguments, ct).ConfigureAwait(false),
                "read_artifact" when packs.Contains(WorkerMcpServer.ArtifactsPack) =>
                    await ExecuteReadArtifactAsync(registration, defaultArtifactStore, arguments, ct).ConfigureAwait(false),
                "list_artifacts" when packs.Contains(WorkerMcpServer.ArtifactsPack) =>
                    await ExecuteListArtifactsAsync(registration, defaultArtifactStore, ct).ConfigureAwait(false),
                "mcp_status" when packs.Contains(WorkerMcpServer.DiagnosticsPack) =>
                    ExecuteMcpStatus(getStatus),
                _ when packs.Contains(WorkerMcpServer.CustomPack) && customTools.TryGetValue(toolName, out ICustomMcpTool? customTool) =>
                    await ExecuteCustomToolAsync(registration, customTool, arguments, ct).ConfigureAwait(false),
                _ => null,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or TimeoutException or IOException)
        {
            return McpToolCallResult.Text(SecretRedactor.Redact(ex.Message), isError: true);
        }
    }

    private static Tool CreateTool(string name, string description, string inputSchemaJson)
    {
        string canonicalSchema = DeterministicSchemaWriter.CanonicalizeJson(inputSchemaJson);
        using JsonDocument schemaDoc = JsonDocument.Parse(canonicalSchema);
        return new Tool
        {
            Name = name,
            Description = description,
            InputSchema = schemaDoc.RootElement.Clone(),
        };
    }

    private static async Task<McpToolCallResult> ExecuteBroadcastStatusAsync(
        SessionCapabilityRegistration registration,
        ICollaborationBusHandler? defaultHandler,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        ICollaborationBusHandler? handler = registration.CollaborationHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Collaboration bus handler is not configured.", isError: true);
        }

        string status = GetRequiredString(arguments, "status");
        string summary = GetRequiredString(arguments, "summary");
        int? progressPct = GetOptionalInt32(arguments, "progressPct");
        if (progressPct is < 0 or > 100)
        {
            return McpToolCallResult.Text("Parameter 'progressPct' must be between 0 and 100.", isError: true);
        }

        BroadcastStatusResult result = await handler
            .BroadcastStatusAsync(registration.SessionId, status, summary, progressPct, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.BroadcastStatusResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private static async Task<McpToolCallResult> ExecuteSendMessageAsync(
        SessionCapabilityRegistration registration,
        ICollaborationBusHandler? defaultHandler,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        ICollaborationBusHandler? handler = registration.CollaborationHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Collaboration bus handler is not configured.", isError: true);
        }

        string to = GetRequiredString(arguments, "to");
        string content = GetRequiredString(arguments, "content");
        bool urgent = GetOptionalBoolean(arguments, "urgent", defaultValue: false);

        CollaborationMessageResult result = await handler
            .SendMessageAsync(registration.SessionId, to, content, urgent, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.CollaborationMessageResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private static async Task<McpToolCallResult> ExecuteReadInboxAsync(
        SessionCapabilityRegistration registration,
        ICollaborationBusHandler? defaultHandler,
        CancellationToken ct)
    {
        ICollaborationBusHandler? handler = registration.CollaborationHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Collaboration bus handler is not configured.", isError: true);
        }

        IReadOnlyList<InboxMessageItem> messages = await handler
            .ReadInboxAsync(registration.SessionId, ct)
            .ConfigureAwait(false);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("messages"u8);
            JsonSerializer.Serialize(writer, messages, McpJsonContext.Default.IReadOnlyListInboxMessageItem);
            writer.WriteEndObject();
        }

        return McpToolCallResult.Text(Encoding.UTF8.GetString(DeterministicSchemaWriter.CanonicalizeUtf8(buffer.WrittenSpan)));
    }

    private static async Task<McpToolCallResult> ExecuteSpawnSubagentAsync(
        SessionCapabilityRegistration registration,
        ISubagentBusHandler? defaultHandler,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        ISubagentBusHandler? handler = registration.SubagentHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Subagent bus handler is not configured.", isError: true);
        }

        SpawnSubagentRequest request = new(
            Agent: GetRequiredString(arguments, "agent"),
            Brief: GetRequiredString(arguments, "brief"),
            ArtifactRefs: GetOptionalStringArray(arguments, "artifactRefs"),
            Branch: GetOptionalString(arguments, "branch"));

        SpawnSubagentResult result = await handler
            .SpawnSubagentAsync(registration.SessionId, request, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.SpawnSubagentResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private static async Task<McpToolCallResult> ExecuteForkSubagentAsync(
        SessionCapabilityRegistration registration,
        ISubagentBusHandler? defaultHandler,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        ISubagentBusHandler? handler = registration.SubagentHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Subagent bus handler is not configured.", isError: true);
        }

        string branchName = GetRequiredString(arguments, "branchName");
        string taskPrompt = GetRequiredString(arguments, "taskPrompt");

        ForkSubagentResult result = await handler
            .ForkSubagentAsync(registration.SessionId, branchName, taskPrompt, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.ForkSubagentResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private static async Task<McpToolCallResult> ExecuteSpawnParallelAsync(
        SessionCapabilityRegistration registration,
        ISubagentBusHandler? defaultHandler,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        ISubagentBusHandler? handler = registration.SubagentHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Subagent bus handler is not configured.", isError: true);
        }

        if (arguments is null
            || !arguments.TryGetValue("tasks", out JsonElement tasksElement)
            || tasksElement.ValueKind != JsonValueKind.Array)
        {
            return McpToolCallResult.Text("Missing required 'tasks' array parameter.", isError: true);
        }

        List<ParallelTaskSpec> tasks = [];
        foreach (JsonElement item in tasksElement.EnumerateArray())
        {
            tasks.Add(new ParallelTaskSpec(
                Agent: GetRequiredString(item, "agent"),
                Brief: GetRequiredString(item, "brief"),
                ArtifactRefs: GetOptionalStringArray(item, "artifactRefs"),
                Fork: GetOptionalBoolean(item, "fork", defaultValue: false)));
        }

        string joinPolicy = GetRequiredString(arguments, "joinPolicy");
        int? quorum = GetOptionalInt32(arguments, "quorum");

        ParallelSpawnResult result = await handler
            .SpawnParallelAsync(registration.SessionId, tasks, joinPolicy, quorum, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.ParallelSpawnResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private static async Task<McpToolCallResult> ExecuteAwaitSubagentsAsync(
        SessionCapabilityRegistration registration,
        ISubagentBusHandler? defaultHandler,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        ISubagentBusHandler? handler = registration.SubagentHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Subagent bus handler is not configured.", isError: true);
        }

        IReadOnlyList<string> childIds = GetOptionalStringArray(arguments, "childIds") ?? [];
        string message = await handler
            .AwaitSubagentsAsync(registration.SessionId, childIds, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(FormatYieldDirective(message, "Pending child subagents."));
    }

    private static async Task<McpToolCallResult> ExecuteAskHumanAsync(
        SessionCapabilityRegistration registration,
        IHumanGateBusHandler? defaultHandler,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        IHumanGateBusHandler? handler = registration.HumanGateHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Human gate bus handler is not configured.", isError: true);
        }

        string question = GetRequiredString(arguments, "question");
        IReadOnlyList<HumanQuestionOption>? options = ParseQuestionOptions(arguments);
        bool allowFreeText = GetOptionalBoolean(arguments, "allowFreeText", defaultValue: true);

        HumanGateYieldResult result = await handler
            .AskHumanAsync(registration.SessionId, question, options, allowFreeText, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(FormatYieldDirective(result.Message, $"Pending human reply ({result.InteractionId})."));
    }

    private static async Task<McpToolCallResult> ExecuteSubmitPlanAsync(
        SessionCapabilityRegistration registration,
        IHumanGateBusHandler? defaultHandler,
        IArtifactStore? defaultArtifactStore,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        IHumanGateBusHandler? handler = registration.HumanGateHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Human gate bus handler is not configured.", isError: true);
        }

        string title = GetRequiredString(arguments, "title");
        string planMarkdown = GetRequiredString(arguments, "planMarkdown");
        string? taskDagJson = GetOptionalString(arguments, "taskDagJson");

        IArtifactStore? artifactStore = registration.ArtifactStore ?? defaultArtifactStore;
        if (artifactStore is not null)
        {
            string scope = GetArtifactScope(registration);
            string createdBy = registration.AgentSlug ?? registration.SessionId.Value;

            await artifactStore
                .WriteAsync(scope, "PLAN.md", "text/markdown", planMarkdown, createdBy, ct)
                .ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(taskDagJson))
            {
                await artifactStore
                    .WriteAsync(scope, "TASK_DAG.json", "application/json", taskDagJson, createdBy, ct)
                    .ConfigureAwait(false);
            }
        }

        HumanGateYieldResult result = await handler
            .SubmitPlanAsync(registration.SessionId, title, planMarkdown, taskDagJson, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(FormatYieldDirective(result.Message, $"Pending plan approval ({result.InteractionId})."));
    }

    private static async Task<McpToolCallResult> ExecuteRequestApprovalAsync(
        SessionCapabilityRegistration registration,
        IHumanGateBusHandler? defaultHandler,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        IHumanGateBusHandler? handler = registration.HumanGateHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Human gate bus handler is not configured.", isError: true);
        }

        string action = GetRequiredString(arguments, "action");
        string detailsJson = GetRequiredString(arguments, "detailsJson");

        HumanGateYieldResult result = await handler
            .RequestApprovalAsync(registration.SessionId, action, detailsJson, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(FormatYieldDirective(result.Message, $"Pending approval ({result.InteractionId})."));
    }

    private static async Task<McpToolCallResult> ExecuteChooseTransitionAsync(
        SessionCapabilityRegistration registration,
        IStatechartDecisionHandler? defaultHandler,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        IStatechartDecisionHandler? handler = registration.StatechartHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Statechart decision handler is not configured.", isError: true);
        }

        string transitionEvent = GetRequiredString(arguments, "transitionEvent");
        string? payloadJson = GetOptionalString(arguments, "payloadJson");

        StatechartDecisionResult result = await handler
            .ChooseTransitionAsync(registration.SessionId, transitionEvent, payloadJson, ct)
            .ConfigureAwait(false);

        string json = JsonSerializer.Serialize(result, McpJsonContext.Default.StatechartDecisionResult);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private static async Task<McpToolCallResult> ExecuteWriteArtifactAsync(
        SessionCapabilityRegistration registration,
        IArtifactStore? defaultStore,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        IArtifactStore? store = registration.ArtifactStore ?? defaultStore;
        if (store is null)
        {
            return McpToolCallResult.Text("Artifact store is not configured.", isError: true);
        }

        string name = GetRequiredString(arguments, "name");
        string contentType = GetRequiredString(arguments, "contentType");
        string content = GetRequiredString(arguments, "content");
        string scope = GetArtifactScope(registration);
        string createdBy = registration.AgentSlug ?? registration.SessionId.Value;

        ArtifactMetadata metadata = await store
            .WriteAsync(scope, name, contentType, content, createdBy, ct)
            .ConfigureAwait(false);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("artifactId"u8, metadata.ArtifactId);
            writer.WriteNumber("bytes"u8, metadata.Bytes);
            writer.WriteString("sha256"u8, metadata.Sha256);
            writer.WriteEndObject();
        }

        return McpToolCallResult.Text(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private static async Task<McpToolCallResult> ExecuteReadArtifactAsync(
        SessionCapabilityRegistration registration,
        IArtifactStore? defaultStore,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        IArtifactStore? store = registration.ArtifactStore ?? defaultStore;
        if (store is null)
        {
            return McpToolCallResult.Text("Artifact store is not configured.", isError: true);
        }

        string name = GetRequiredString(arguments, "name");
        ArtifactEntry? entry = await store
            .ReadAsync(GetArtifactScope(registration), name, ct)
            .ConfigureAwait(false);

        if (entry is null)
        {
            return McpToolCallResult.Text($"Artifact '{name}' was not found.", isError: true);
        }

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("content"u8, entry.Content);
            writer.WriteString("contentType"u8, entry.Metadata.ContentType);
            writer.WriteString("sha256"u8, entry.Metadata.Sha256);
            writer.WriteEndObject();
        }

        return McpToolCallResult.Text(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private static async Task<McpToolCallResult> ExecuteListArtifactsAsync(
        SessionCapabilityRegistration registration,
        IArtifactStore? defaultStore,
        CancellationToken ct)
    {
        IArtifactStore? store = registration.ArtifactStore ?? defaultStore;
        if (store is null)
        {
            return McpToolCallResult.Text("Artifact store is not configured.", isError: true);
        }

        IReadOnlyList<ArtifactMetadata> items = await store
            .ListAsync(GetArtifactScope(registration), ct)
            .ConfigureAwait(false);

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("items"u8);
            writer.WriteStartArray();
            foreach (ArtifactMetadata item in items)
            {
                writer.WriteStartObject();
                writer.WriteNumber("bytes"u8, item.Bytes);
                writer.WriteString("contentType"u8, item.ContentType);
                if (item.CreatedBy is not null)
                {
                    writer.WriteString("createdBy"u8, item.CreatedBy);
                }

                writer.WriteString("name"u8, item.Name);
                writer.WriteString("sha256"u8, item.Sha256);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return McpToolCallResult.Text(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private static McpToolCallResult ExecuteMcpStatus(Func<McpStatusSnapshot> getStatus)
    {
        McpStatusSnapshot snapshot = getStatus();
        string json = JsonSerializer.Serialize(snapshot, McpJsonContext.Default.McpStatusSnapshot);
        return McpToolCallResult.Text(DeterministicSchemaWriter.CanonicalizeJson(json));
    }

    private static async Task<McpToolCallResult> ExecuteCustomToolAsync(
        SessionCapabilityRegistration registration,
        ICustomMcpTool customTool,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        string argumentsJson = SerializeArguments(arguments);
        McpToolCallResult result = await customTool
            .ExecuteAsync(registration.SessionId, argumentsJson, ct)
            .ConfigureAwait(false);

        if (!result.IsError && result.Content.Length > 0 && result.Content[0] is '{' or '[')
        {
            try
            {
                return result with { Content = DeterministicSchemaWriter.CanonicalizeJson(result.Content) };
            }
            catch (JsonException)
            {
                return result;
            }
        }

        return result;
    }

    private static string SerializeArguments(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return "{}";
        }

        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            foreach (KeyValuePair<string, JsonElement> pair in arguments)
            {
                writer.WritePropertyName(pair.Key);
                pair.Value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string GetArtifactScope(SessionCapabilityRegistration registration) =>
        registration.RunId?.Value ?? registration.SessionId.Value;

    private static string FormatYieldDirective(string? handlerMessage, string fallback)
    {
        string body = string.IsNullOrWhiteSpace(handlerMessage) ? fallback : handlerMessage.Trim();
        if (body.StartsWith(WorkerMcpServer.YieldWaitPrefix, StringComparison.Ordinal))
        {
            return body.Contains(YieldWaitSuffix, StringComparison.Ordinal)
                ? body
                : $"{body} {YieldWaitSuffix}";
        }

        return $"{WorkerMcpServer.YieldWaitPrefix} {body} {YieldWaitSuffix}";
    }

    private static string GetRequiredString(IReadOnlyDictionary<string, JsonElement>? arguments, string propertyName)
    {
        if (arguments is not null
            && arguments.TryGetValue(propertyName, out JsonElement prop)
            && prop.ValueKind == JsonValueKind.String
            && prop.GetString() is { } value)
        {
            return value;
        }

        throw new ArgumentException($"Missing required string parameter '{propertyName}'.", propertyName);
    }

    private static string? GetOptionalString(IReadOnlyDictionary<string, JsonElement>? arguments, string propertyName) =>
        arguments is not null
        && arguments.TryGetValue(propertyName, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool GetOptionalBoolean(
        IReadOnlyDictionary<string, JsonElement>? arguments,
        string propertyName,
        bool defaultValue) =>
        arguments is not null
        && arguments.TryGetValue(propertyName, out JsonElement prop)
        && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : defaultValue;

    private static int? GetOptionalInt32(IReadOnlyDictionary<string, JsonElement>? arguments, string propertyName) =>
        arguments is not null
        && arguments.TryGetValue(propertyName, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt32(out int value)
            ? value
            : null;

    private static List<string>? GetOptionalStringArray(IReadOnlyDictionary<string, JsonElement>? arguments, string propertyName) =>
        arguments is not null && arguments.TryGetValue(propertyName, out JsonElement prop)
            ? ReadStringArray(prop)
            : null;

    private static List<HumanQuestionOption>? ParseQuestionOptions(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null
            || !arguments.TryGetValue("options", out JsonElement prop)
            || prop.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<HumanQuestionOption> options = [];
        foreach (JsonElement item in prop.EnumerateArray())
        {
            options.Add(new HumanQuestionOption(
                Id: GetRequiredString(item, "id"),
                Label: GetRequiredString(item, "label"),
                Description: GetOptionalString(item, "description")));
        }

        return options;
    }

    private static string GetRequiredString(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propertyName, out JsonElement prop)
            && prop.ValueKind == JsonValueKind.String
            && prop.GetString() is { } value)
        {
            return value;
        }

        throw new ArgumentException($"Missing required string parameter '{propertyName}'.", propertyName);
    }

    private static string? GetOptionalString(JsonElement obj, string propertyName) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(propertyName, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool GetOptionalBoolean(JsonElement obj, string propertyName, bool defaultValue) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(propertyName, out JsonElement prop)
        && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : defaultValue;

    private static List<string>? GetOptionalStringArray(JsonElement obj, string propertyName) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(propertyName, out JsonElement prop)
            ? ReadStringArray(prop)
            : null;

    private static List<string>? ReadStringArray(JsonElement prop)
    {
        if (prop.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<string> items = [];
        foreach (JsonElement element in prop.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.String && element.GetString() is { } value)
            {
                items.Add(value);
            }
        }

        return items;
    }
}
