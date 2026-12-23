namespace AgentSdk.Statechart;

/// <summary>
/// Defines a single node in a hierarchical or parallel statechart.
/// </summary>
public sealed record StateNode
{
    /// <summary>
    /// Gets the unique identifier of the state node.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets the structural kind of the state node.
    /// </summary>
    public StateNodeKind Kind { get; init; } = StateNodeKind.Atomic;

    /// <summary>
    /// Gets the identifier of the initial child state for compound nodes or default target for history nodes.
    /// </summary>
    public string? InitialChildId { get; init; }

    /// <summary>
    /// Gets the identifier of the parent state node, or <see langword="null"/> for root-level nodes.
    /// </summary>
    public string? ParentId { get; init; }

    /// <summary>
    /// Gets the ordered identifiers of direct child state nodes.
    /// </summary>
    public IReadOnlyList<string> ChildIds { get; init; } = [];

    /// <summary>
    /// Gets an optional human-readable description of the state.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// Gets an optional stage gate name required to exit this state.
    /// </summary>
    public string? RequiredStageGate { get; init; }

    /// <summary>
    /// Gets an optional canonical agent slug associated with this state.
    /// </summary>
    public string? AgentSlug { get; init; }
}
