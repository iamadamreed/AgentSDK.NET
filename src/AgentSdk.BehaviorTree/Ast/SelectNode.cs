namespace AgentSdk.BehaviorTree;

/// <summary>
/// Priority/reactive selector evaluating children in order until one matches or parks.
/// At the tree root, leading rule or guard-only selector branches act as global reflexes evaluated on every event.
/// </summary>
public sealed record SelectNode : BehaviorNode
{
    /// <summary>Gets the ordered child nodes or node references.</summary>
    public required IReadOnlyList<BehaviorChild> Children { get; init; }
}
