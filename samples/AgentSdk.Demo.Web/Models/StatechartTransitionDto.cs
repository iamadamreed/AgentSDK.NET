namespace AgentSdk.Demo.Web;

internal sealed record StatechartTransitionDto(
    string SourceStateId,
    string TargetStateId,
    string EventName);
