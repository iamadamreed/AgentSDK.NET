namespace AgentSdk.BehaviorTree;

/// <summary>
/// Effect requesting deterministic evaluation of a stage gate.
/// </summary>
/// <param name="GateName">Stage gate name.</param>
/// <param name="NodeId">Node identifier emitting this effect.</param>
/// <param name="Placement">Optional distributed placement constraints for routing this gate evaluation.</param>
public sealed record EvaluateGateEffect(
    string GateName,
    string NodeId,
    NodePlacementSpec? Placement = null) : BehaviorEffect;
