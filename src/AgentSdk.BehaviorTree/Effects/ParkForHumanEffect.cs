namespace AgentSdk.BehaviorTree;

/// <summary>
/// Effect requesting the run to hibernate at <c>0 MB</c> RAM awaiting human or external resolution.
/// </summary>
/// <param name="Reason">Human-readable park reason.</param>
/// <param name="ParkedSummary">Summary of active leaf cursor(s) captured on park.</param>
public sealed record ParkForHumanEffect(
    string Reason,
    string ParkedSummary) : BehaviorEffect;
