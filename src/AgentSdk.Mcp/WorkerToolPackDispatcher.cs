using System.Text.Json;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Security;
using Microsoft.IO;
using ModelContextProtocol.Protocol;

namespace AgentSdk.Mcp;

internal static class WorkerToolPackDispatcher
{
    private const string YieldWaitSuffix = "End turn cleanly now.";
    private const string EmptyObjectSchema = """{"additionalProperties":false,"properties":{},"type":"object"}""";

    // Pre-parsed canonical built-in tool descriptors cached once per process.
    private static readonly Tool[] s_collaborationTools =
    [
        CreateCanonicalTool("broadcast_status", "Publishes a latest-value status snapshot for this session.", BuiltInMcpToolSchemas.BroadcastStatusInputSchemaJson),
        CreateCanonicalTool("read_inbox", "Drains unread governed messages delivered to this session.", EmptyObjectSchema),
        CreateCanonicalTool("send_message", "Routes a governed message to another session or agent.", BuiltInMcpToolSchemas.SendMessageInputSchemaJson),
    ];

    private static readonly Tool[] s_subagentTools =
    [
        CreateCanonicalTool("await_subagents", "Records a durable wait for child subagents and yields cleanly.", BuiltInMcpToolSchemas.AwaitSubagentsInputSchemaJson),
        CreateCanonicalTool("fork_subagent", "Forks the current session onto a new isolated branch.", BuiltInMcpToolSchemas.ForkSubagentInputSchemaJson),
        CreateCanonicalTool("spawn_parallel", "Enqueues multiple child subagents concurrently.", BuiltInMcpToolSchemas.SpawnParallelInputSchemaJson),
        CreateCanonicalTool("spawn_subagent", "Creates a fresh child subagent session for an agent package.", BuiltInMcpToolSchemas.SpawnSubagentInputSchemaJson),
    ];

    private static readonly Tool[] s_humanGateTools =
    [
        CreateCanonicalTool("ask_human", "Asks a human responder a question and yields cleanly.", BuiltInMcpToolSchemas.AskHumanInputSchemaJson),
        CreateCanonicalTool("submit_plan", "Stores a plan artifact, requests approval, and yields cleanly.", BuiltInMcpToolSchemas.SubmitPlanInputSchemaJson),
        CreateCanonicalTool("request_approval", "Requests human approval for a sensitive action and yields cleanly.", BuiltInMcpToolSchemas.RequestApprovalInputSchemaJson),
    ];

    private static readonly Tool[] s_behaviorTreeTools =
    [
        CreateCanonicalTool("choose_branch", "Evaluates a guarded Behavior Tree branch decision synchronously.", BuiltInMcpToolSchemas.ChooseBranchInputSchemaJson),
    ];

    private static readonly Tool[] s_artifactTools =
    [
        CreateCanonicalTool("write_artifact", "Persists a named handoff artifact in the current run scope.", BuiltInMcpToolSchemas.WriteArtifactInputSchemaJson),
        CreateCanonicalTool("read_artifact", "Reads a named artifact from the current run scope.", BuiltInMcpToolSchemas.ReadArtifactInputSchemaJson),
        CreateCanonicalTool("list_artifacts", "Lists all artifacts stored in the current run scope.", EmptyObjectSchema),
    ];

    private static readonly Tool[] s_diagnosticsTools =
    [
        CreateCanonicalTool("mcp_status", "Returns a diagnostics snapshot of MCP server status and registered upstreams.", EmptyObjectSchema),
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

        if (packs.Contains(WorkerMcpServer.BehaviorTreePack))
        {
            tools.AddRange(s_behaviorTreeTools);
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
                tools.Add(CreateCanonicalTool(
                    tool.Name,
                    tool.Description,
                    DeterministicSchemaWriter.CanonicalizeJson(tool.InputSchemaJson),
                    tool.Annotations));
            }
        }

        tools.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return new ListToolsResult { Tools = tools };
    }

    public static ListToolsResult BuildCustomServerListToolsResult(Dictionary<string, ICustomMcpTool> customTools)
    {
        List<Tool> tools = new(customTools.Count);
        foreach (ICustomMcpTool tool in customTools.Values)
        {
            tools.Add(CreateCanonicalTool(
                tool.Name,
                tool.Description,
                DeterministicSchemaWriter.CanonicalizeJson(tool.InputSchemaJson),
                tool.Annotations));
        }

        tools.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        return new ListToolsResult { Tools = tools };
    }

    public static async Task<McpToolCallResult?> ExecuteCustomServerToolAsync(
        SessionCapabilityRegistration registration,
        Dictionary<string, ICustomMcpTool> customTools,
        string toolName,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        if (!customTools.TryGetValue(toolName, out ICustomMcpTool? customTool))
        {
            return null;
        }

        try
        {
            return await ExecuteCustomToolAsync(registration, customTool, arguments, ct).ConfigureAwait(false);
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
        IBehaviorDecisionHandler? defaultBehaviorHandler,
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
                "choose_branch" when packs.Contains(WorkerMcpServer.BehaviorTreePack) =>
                    await ExecuteChooseBranchAsync(registration, defaultBehaviorHandler, arguments, ct).ConfigureAwait(false),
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

    private static Tool CreateCanonicalTool(
        string name,
        string description,
        string canonicalSchema,
        McpToolAnnotations? annotations = null)
    {
        using JsonDocument schemaDoc = JsonDocument.Parse(canonicalSchema);
        return new Tool
        {
            Name = name,
            Description = description,
            InputSchema = schemaDoc.RootElement.Clone(),
            Annotations = ToProtocolAnnotations(annotations),
        };
    }

    private static ToolAnnotations? ToProtocolAnnotations(McpToolAnnotations? annotations)
    {
        if (annotations is null)
        {
            return null;
        }

        return new ToolAnnotations
        {
            Title = annotations.Title,
            ReadOnlyHint = annotations.ReadOnlyHint,
            DestructiveHint = annotations.DestructiveHint,
            IdempotentHint = annotations.IdempotentHint,
            OpenWorldHint = annotations.OpenWorldHint,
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

        BuiltInMcpToolSchemas.BindBroadcastStatusArgs(arguments, out string status, out string summary, out int? progressPct);

        BroadcastStatusResult result = await handler
            .BroadcastStatusAsync(registration.SessionId, status, summary, progressPct, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(JsonSerializer.Serialize(result, McpJsonContext.Default.BroadcastStatusResult));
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

        BuiltInMcpToolSchemas.BindSendMessageArgs(arguments, out string to, out string content, out bool urgent);

        CollaborationMessageResult result = await handler
            .SendMessageAsync(registration.SessionId, to, content, urgent, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(JsonSerializer.Serialize(result, McpJsonContext.Default.CollaborationMessageResult));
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

        InboxMessagesEnvelope envelope = new(messages);
        return McpToolCallResult.Text(JsonSerializer.Serialize(envelope, McpJsonContext.Default.InboxMessagesEnvelope));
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

        BuiltInMcpToolSchemas.BindSpawnSubagentArgs(
            arguments,
            out string agent,
            out string brief,
            out IReadOnlyList<string>? artifactRefs,
            out string? branch);

        SpawnSubagentRequest request = new(agent, brief, artifactRefs, branch);

        SpawnSubagentResult result = await handler
            .SpawnSubagentAsync(registration.SessionId, request, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(JsonSerializer.Serialize(result, McpJsonContext.Default.SpawnSubagentResult));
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

        BuiltInMcpToolSchemas.BindForkSubagentArgs(arguments, out string branchName, out string taskPrompt);

        ForkSubagentResult result = await handler
            .ForkSubagentAsync(registration.SessionId, branchName, taskPrompt, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(JsonSerializer.Serialize(result, McpJsonContext.Default.ForkSubagentResult));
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

        BuiltInMcpToolSchemas.BindSpawnParallelArgs(
            arguments,
            out IReadOnlyList<ParallelTaskSpec> tasks,
            out string joinPolicy,
            out int? quorum);

        ParallelSpawnResult result = await handler
            .SpawnParallelAsync(registration.SessionId, tasks, joinPolicy, quorum, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(JsonSerializer.Serialize(result, McpJsonContext.Default.ParallelSpawnResult));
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

        BuiltInMcpToolSchemas.BindAwaitSubagentsArgs(arguments, out IReadOnlyList<string> childIds);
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

        BuiltInMcpToolSchemas.BindAskHumanArgs(
            arguments,
            out string question,
            out IReadOnlyList<HumanQuestionOption>? options,
            out bool allowFreeText);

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

        BuiltInMcpToolSchemas.BindSubmitPlanArgs(
            arguments,
            out string title,
            out string planMarkdown,
            out string? taskDagJson);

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

        BuiltInMcpToolSchemas.BindRequestApprovalArgs(arguments, out string action, out string detailsJson);

        HumanGateYieldResult result = await handler
            .RequestApprovalAsync(registration.SessionId, action, detailsJson, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(FormatYieldDirective(result.Message, $"Pending approval ({result.InteractionId})."));
    }

    private static async Task<McpToolCallResult> ExecuteChooseBranchAsync(
        SessionCapabilityRegistration registration,
        IBehaviorDecisionHandler? defaultHandler,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        IBehaviorDecisionHandler? handler = registration.BehaviorHandler ?? defaultHandler;
        if (handler is null)
        {
            return McpToolCallResult.Text("Behavior Tree decision handler is not configured.", isError: true);
        }

        BuiltInMcpToolSchemas.BindChooseBranchArgs(arguments, out string cue, out string? payloadJson);

        BehaviorDecisionResult result = await handler
            .ChooseBranchAsync(registration.SessionId, cue, payloadJson, ct)
            .ConfigureAwait(false);

        return McpToolCallResult.Text(JsonSerializer.Serialize(result, McpJsonContext.Default.BehaviorDecisionResult));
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

        BuiltInMcpToolSchemas.BindWriteArtifactArgs(
            arguments,
            out string name,
            out string contentType,
            out string content);
        string scope = GetArtifactScope(registration);
        string createdBy = registration.AgentSlug ?? registration.SessionId.Value;

        ArtifactMetadata metadata = await store
            .WriteAsync(scope, name, contentType, content, createdBy, ct)
            .ConfigureAwait(false);

        WriteArtifactResult result = new(metadata.ArtifactId, metadata.Bytes, metadata.Sha256);
        return McpToolCallResult.Text(JsonSerializer.Serialize(result, McpJsonContext.Default.WriteArtifactResult));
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

        BuiltInMcpToolSchemas.BindReadArtifactArgs(arguments, out string name);
        ArtifactEntry? entry = await store
            .ReadAsync(GetArtifactScope(registration), name, ct)
            .ConfigureAwait(false);

        if (entry is null)
        {
            return McpToolCallResult.Text($"Artifact '{name}' was not found.", isError: true);
        }

        ReadArtifactResult result = new(entry.Content, entry.Metadata.ContentType, entry.Metadata.Sha256);
        return McpToolCallResult.Text(JsonSerializer.Serialize(result, McpJsonContext.Default.ReadArtifactResult));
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

        ArtifactListItem[] projected = new ArtifactListItem[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            ArtifactMetadata item = items[i];
            projected[i] = new ArtifactListItem(item.Bytes, item.ContentType, item.CreatedBy, item.Name, item.Sha256);
        }

        ListArtifactsResult result = new(projected);
        return McpToolCallResult.Text(JsonSerializer.Serialize(result, McpJsonContext.Default.ListArtifactsResult));
    }

    private static McpToolCallResult ExecuteMcpStatus(Func<McpStatusSnapshot> getStatus)
    {
        McpStatusSnapshot snapshot = getStatus();
        return McpToolCallResult.Text(JsonSerializer.Serialize(snapshot, McpJsonContext.Default.McpStatusSnapshot));
    }

    private static async Task<McpToolCallResult> ExecuteCustomToolAsync(
        SessionCapabilityRegistration registration,
        ICustomMcpTool customTool,
        IReadOnlyDictionary<string, JsonElement>? arguments,
        CancellationToken ct)
    {
        McpToolCallResult result = await customTool
            .ExecuteAsync(registration.SessionId, arguments, ct)
            .ConfigureAwait(false);

        return CanonicalizeCustomToolResult(result);
    }

    private static McpToolCallResult CanonicalizeCustomToolResult(McpToolCallResult result)
    {
        if (result.IsError)
        {
            return result;
        }

        string canonicalContent = CanonicalizeIfJson(result.Content);
        if (result.Blocks is not { Count: > 0 } blocks)
        {
            return ReferenceEquals(canonicalContent, result.Content)
                ? result
                : result with { Content = canonicalContent };
        }

        McpContentBlock[]? updatedBlocks = null;
        for (int i = 0; i < blocks.Count; i++)
        {
            McpContentBlock block = blocks[i];
            if (block.Kind != McpContentKind.Text || block.Text is null)
            {
                continue;
            }

            string canonicalText = CanonicalizeIfJson(block.Text);
            if (!ReferenceEquals(canonicalText, block.Text))
            {
                updatedBlocks ??= [.. blocks];
                updatedBlocks[i] = block with { Text = canonicalText };
            }
        }

        if (updatedBlocks is null && ReferenceEquals(canonicalContent, result.Content))
        {
            return result;
        }

        return result with
        {
            Content = canonicalContent,
            Blocks = updatedBlocks ?? result.Blocks,
        };
    }

    private static string CanonicalizeIfJson(string text)
    {
        if (text.Length > 0 && text[0] is '{' or '[')
        {
            try
            {
                return DeterministicSchemaWriter.CanonicalizeJson(text);
            }
            catch (JsonException)
            {
                return text;
            }
        }

        return text;
    }

    internal static string SerializeArguments(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return "{}";
        }

        using RecyclableMemoryStream buffer = McpRecyclableStreams.Manager.GetStream("mcp.args");
        Utf8JsonWriter writer = McpRecyclableStreams.RentWriter(buffer);
        try
        {
            writer.WriteStartObject();
            foreach (KeyValuePair<string, JsonElement> pair in arguments)
            {
                writer.WritePropertyName(pair.Key);
                pair.Value.WriteTo(writer);
            }

            writer.WriteEndObject();
            writer.Flush();
        }
        finally
        {
            McpRecyclableStreams.ReturnWriter(writer);
        }

        return McpRecyclableStreams.GetString(buffer.GetReadOnlySequence());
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
}
