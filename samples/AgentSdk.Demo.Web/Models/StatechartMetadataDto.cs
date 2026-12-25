namespace AgentSdk.Demo.Web;

internal sealed record StatechartMetadataDto(
    string Id,
    string Version,
    string InitialStateId,
    bool IsValid,
    int ExploredStates,
    int ViolationCount,
    string Mermaid,
    IReadOnlyList<StatechartNodeDto> States,
    IReadOnlyList<StatechartTransitionDto> Transitions);
