namespace AgentSdk.Demo.Web;

internal sealed record FactoryRunView(
    string RunId,
    string Status,
    string TaskPrompt,
    string CoderProvider,
    string ReviewerProvider,
    IReadOnlyList<string> ActiveStates,
    IReadOnlyList<string> CompletedStates,
    IReadOnlyList<string> PassedGates,
    bool AwaitingHumanApproval,
    string? PlanMarkdown,
    string? ImplementationOutput,
    string? CodeReviewOutput,
    string? SecurityAuditOutput,
    string? HumanComment,
    string? WorkspaceStatus,
    IReadOnlyList<FactoryTimelineEntry> Timeline,
    IReadOnlyList<FactoryGateVerdictDto> GateVerdicts,
    string? RejectedImplementationOutput = null);
