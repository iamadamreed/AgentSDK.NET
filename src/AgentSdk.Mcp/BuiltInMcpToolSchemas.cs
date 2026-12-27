namespace AgentSdk.Mcp;

[GeneratedMcpToolPack]
internal static partial class BuiltInMcpToolSchemas
{
    [McpTool("broadcast_status", "Publishes a latest-value status snapshot for this session.", Pack = WorkerMcpServer.CollaborationPack)]
    public static partial void BroadcastStatus(
        string status,
        string summary,
        [McpToolParam(Minimum = 0, Maximum = 100)] int? progressPct = null);

    [McpTool("send_message", "Routes a governed message to another session or agent.", Pack = WorkerMcpServer.CollaborationPack)]
    public static partial void SendMessage(
        string to,
        string content,
        bool urgent = false);

    [McpTool("spawn_subagent", "Creates a fresh child subagent session for an agent package.", Pack = WorkerMcpServer.SubagentsPack)]
    public static partial void SpawnSubagent(
        string agent,
        string brief,
        IReadOnlyList<string>? artifactRefs = null,
        string? branch = null);

    [McpTool("fork_subagent", "Forks the current session onto a new isolated branch.", Pack = WorkerMcpServer.SubagentsPack)]
    public static partial void ForkSubagent(
        string branchName,
        string taskPrompt);

    [McpTool("spawn_parallel", "Enqueues multiple child subagents concurrently.", Pack = WorkerMcpServer.SubagentsPack)]
    public static partial void SpawnParallel(
        IReadOnlyList<ParallelTaskSpec> tasks,
        [McpToolParam(AllowedValues = ["all", "quorum"])] string joinPolicy,
        int? quorum = null);

    [McpTool("await_subagents", "Records a durable wait for child subagents and yields cleanly.", Pack = WorkerMcpServer.SubagentsPack)]
    public static partial void AwaitSubagents(
        IReadOnlyList<string> childIds);

    [McpTool("ask_human", "Asks a human responder a question and yields cleanly.", Pack = WorkerMcpServer.HumanGatesPack)]
    public static partial void AskHuman(
        string question,
        IReadOnlyList<HumanQuestionOption>? options = null,
        bool allowFreeText = true);

    [McpTool("submit_plan", "Stores a plan artifact, requests approval, and yields cleanly.", Pack = WorkerMcpServer.HumanGatesPack)]
    public static partial void SubmitPlan(
        string title,
        string planMarkdown,
        string? taskDagJson = null);

    [McpTool("request_approval", "Requests human approval for a sensitive action and yields cleanly.", Pack = WorkerMcpServer.HumanGatesPack)]
    public static partial void RequestApproval(
        string action,
        string detailsJson);

    [McpTool("choose_branch", "Evaluates a guarded Behavior Tree branch decision synchronously.", Pack = WorkerMcpServer.BehaviorTreePack)]
    public static partial void ChooseBranch(
        string cue,
        string? payloadJson = null);

    [McpTool("write_artifact", "Persists a named handoff artifact in the current run scope.", Pack = WorkerMcpServer.ArtifactsPack)]
    public static partial void WriteArtifact(
        string name,
        string contentType,
        string content);

    [McpTool("read_artifact", "Reads a named artifact from the current run scope.", Pack = WorkerMcpServer.ArtifactsPack)]
    public static partial void ReadArtifact(
        string name);

    // Partial implementations are never invoked at runtime; these methods exist solely as schema declarations.
    public static partial void BroadcastStatus(string status, string summary, int? progressPct) => throw new NotSupportedException();
    public static partial void SendMessage(string to, string content, bool urgent) => throw new NotSupportedException();
    public static partial void SpawnSubagent(string agent, string brief, IReadOnlyList<string>? artifactRefs, string? branch) => throw new NotSupportedException();
    public static partial void ForkSubagent(string branchName, string taskPrompt) => throw new NotSupportedException();
    public static partial void SpawnParallel(IReadOnlyList<ParallelTaskSpec> tasks, string joinPolicy, int? quorum) => throw new NotSupportedException();
    public static partial void AwaitSubagents(IReadOnlyList<string> childIds) => throw new NotSupportedException();
    public static partial void AskHuman(string question, IReadOnlyList<HumanQuestionOption>? options, bool allowFreeText) => throw new NotSupportedException();
    public static partial void SubmitPlan(string title, string planMarkdown, string? taskDagJson) => throw new NotSupportedException();
    public static partial void RequestApproval(string action, string detailsJson) => throw new NotSupportedException();
    public static partial void ChooseBranch(string cue, string? payloadJson) => throw new NotSupportedException();
    public static partial void WriteArtifact(string name, string contentType, string content) => throw new NotSupportedException();
    public static partial void ReadArtifact(string name) => throw new NotSupportedException();
}
