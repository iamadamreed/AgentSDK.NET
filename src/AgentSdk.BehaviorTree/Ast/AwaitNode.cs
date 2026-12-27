namespace AgentSdk.BehaviorTree;

/// <summary>
/// Leaf node parking at <c>0 MB</c> RAM for a human decision, approval gate, or external signal,
/// then dispatching matched <see cref="Branches"/> in priority order.
/// </summary>
public sealed record AwaitNode : BehaviorNode
{
    /// <summary>Gets an optional gate name evaluated on entry; when null, emits <see cref="ParkForHumanEffect"/>.</summary>
    public string? GateName { get; init; }

    /// <summary>Gets an optional human-readable wait reason.</summary>
    public string? Reason { get; init; }

    /// <summary>Gets optional stage gate names required prior to entering this wait.</summary>
    public IReadOnlyList<string>? RequiresGates { get; init; }

    /// <summary>Gets the ordered rule branches evaluated while parked at this node.</summary>
    public IReadOnlyList<RuleNode> Branches { get; init; } = [];

    /// <summary>Gets an optional fallback target when no branch matches.</summary>
    public NextTarget? Otherwise { get; init; }
}
