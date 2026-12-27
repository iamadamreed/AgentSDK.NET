namespace AgentSdk.BehaviorTree;

/// <summary>
/// Effect requesting deterministic evaluation of a stage gate.
/// </summary>
/// <param name="GateName">Stage gate name.</param>
/// <param name="NodeId">Node identifier emitting this effect.</param>
public sealed record EvaluateGateEffect(
    string GateName,
    string NodeId) : BehaviorEffect;
