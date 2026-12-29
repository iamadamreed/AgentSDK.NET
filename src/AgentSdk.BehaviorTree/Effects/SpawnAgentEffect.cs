namespace AgentSdk.BehaviorTree;

/// <summary>
/// Effect requesting execution of an agent turn associated with a Behavior Tree leaf.
/// </summary>
/// <param name="AgentSlug">Canonical agent package slug.</param>
/// <param name="NodeId">Node identifier emitting this effect.</param>
/// <param name="PromptTemplate">Optional prompt template override.</param>
/// <param name="SessionMode">Session execution mode (<c>"spawn"</c>, <c>"resume"</c>, or <c>"fork"</c>).</param>
/// <param name="Placement">Optional distributed placement constraints for routing this agent turn.</param>
public sealed record SpawnAgentEffect(
    string AgentSlug,
    string NodeId,
    string? PromptTemplate = null,
    string SessionMode = "spawn",
    NodePlacementSpec? Placement = null) : BehaviorEffect;
