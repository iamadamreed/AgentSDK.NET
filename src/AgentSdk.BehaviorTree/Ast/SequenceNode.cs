namespace AgentSdk.BehaviorTree;

/// <summary>
/// Ordered pipeline composite advancing to the next child only after the current child succeeds.
/// </summary>
public sealed record SequenceNode : BehaviorNode
{
    /// <summary>Gets the ordered sequence step children.</summary>
    public required IReadOnlyList<BehaviorChild> Children { get; init; }

    /// <summary>Gets an optional target executed when any child fails.</summary>
    public NextTarget? OnFail { get; init; }
}
