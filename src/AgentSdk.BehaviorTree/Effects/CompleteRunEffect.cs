namespace AgentSdk.BehaviorTree;

/// <summary>
/// Effect marking the run as terminally completed or aborted.
/// </summary>
/// <param name="Outcome">Terminal outcome label (for example <c>"done"</c> or <c>"aborted"</c>).</param>
/// <param name="NodeId">Terminal node identifier.</param>
public sealed record CompleteRunEffect(
    string Outcome,
    string NodeId) : BehaviorEffect;
