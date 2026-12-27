namespace AgentSdk.BehaviorTree;

/// <summary>
/// Effect escalating the run to a human operator.
/// </summary>
/// <param name="Reason">Human-readable escalation reason.</param>
/// <param name="NodeId">Node identifier where escalation originated.</param>
public sealed record EscalateEffect(
    string Reason,
    string NodeId) : BehaviorEffect;
