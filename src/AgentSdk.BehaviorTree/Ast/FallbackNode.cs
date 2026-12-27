namespace AgentSdk.BehaviorTree;

/// <summary>
/// Sequential fallback composite trying children in order; advances to the next child only when the current child fails.
/// </summary>
public sealed record FallbackNode : BehaviorNode
{
    /// <summary>Gets the ordered fallback tier children.</summary>
    public required IReadOnlyList<BehaviorChild> Children { get; init; }

    /// <summary>Gets an optional target executed if all fallback tiers fail.</summary>
    public NextTarget? Otherwise { get; init; }
}
