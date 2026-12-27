namespace AgentSdk.BehaviorTree;

/// <summary>Join semantics for a <see cref="ParallelNode"/>.</summary>
public enum ParallelJoinMode
{
    /// <summary>All branches must succeed; first failure cancels remaining siblings and fails.</summary>
    All = 1,

    /// <summary>First succeeding branch wins and cancels remaining siblings.</summary>
    Any = 2,

    /// <summary>Succeeds once <see cref="ParallelNode.Quorum"/> branches succeed and cancels remaining siblings.</summary>
    Quorum = 3,
}
