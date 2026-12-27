namespace AgentSdk.BehaviorTree;

/// <summary>
/// Effect requesting cancellation of an in-flight sibling agent leaf when a parallel composite
/// short-circuits on failure, <c>Any</c> win, or <c>Quorum</c> completion.
/// </summary>
/// <param name="NodeId">Active leaf node identifier to cancel.</param>
/// <param name="Reason">Human-readable cancellation reason.</param>
public sealed record CancelAgentEffect(
    string NodeId,
    string Reason) : BehaviorEffect;
