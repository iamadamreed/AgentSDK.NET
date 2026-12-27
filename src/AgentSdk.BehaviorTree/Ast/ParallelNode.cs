namespace AgentSdk.BehaviorTree;

/// <summary>
/// Concurrent multi-cursor composite running all child branches simultaneously with instant sibling cancellation on short-circuit.
/// </summary>
public sealed record ParallelNode : BehaviorNode
{
    /// <summary>Gets the join completion policy (<see cref="ParallelJoinMode.All"/>, <see cref="ParallelJoinMode.Any"/>, or <see cref="ParallelJoinMode.Quorum"/>).</summary>
    public ParallelJoinMode Join { get; init; } = ParallelJoinMode.All;

    /// <summary>Gets the minimum number of succeeding branches required when <see cref="Join"/> is <see cref="ParallelJoinMode.Quorum"/>.</summary>
    public int Quorum { get; init; }

    /// <summary>Gets the concurrent branch children.</summary>
    public required IReadOnlyList<BehaviorChild> Children { get; init; }

    /// <summary>Gets an optional target executed when the parallel join fails.</summary>
    public NextTarget? OnFail { get; init; }

    /// <summary>Gets an optional counter name spent when the parallel join fails.</summary>
    public string? SpendOnFail { get; init; }
}
