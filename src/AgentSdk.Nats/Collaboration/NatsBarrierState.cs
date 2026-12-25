namespace AgentSdk.Nats.Collaboration;

/// <summary>
/// Durable KV compare-and-swap state for a parallel subagent join barrier stored at
/// <c>barrier.&lt;groupId&gt;</c> inside the <c>&lt;P&gt;_META</c> bucket.
/// </summary>
/// <param name="GroupId">Identifier of the parallel task group.</param>
/// <param name="ParentSessionId">Parent session awaiting completion.</param>
/// <param name="RootRunId">Owning root run identifier.</param>
/// <param name="JoinPolicy">Normalized join policy (<c>"all"</c> or <c>"quorum"</c>).</param>
/// <param name="RequiredCount">Number of children required to satisfy the policy.</param>
/// <param name="TotalCount">Total number of children registered in the group.</param>
/// <param name="ChildIds">Identifiers of all children registered in the group.</param>
/// <param name="SucceededChildIds">Identifiers of children that completed successfully.</param>
/// <param name="FailedChildIds">Identifiers of children that failed.</param>
/// <param name="WakeEmitted">Indicates whether the single-winner parent wake has been claimed.</param>
/// <param name="IsEarlyUnreachableWake">Indicates whether the wake fired early because quorum became unreachable.</param>
/// <param name="CreatedAtUtc">UTC timestamp when the barrier was created pre-enqueue.</param>
/// <param name="TriggeredAtUtc">UTC timestamp when the wake trigger was claimed, if triggered.</param>
public sealed record NatsBarrierState(
    string GroupId,
    string ParentSessionId,
    string RootRunId,
    string JoinPolicy,
    int RequiredCount,
    int TotalCount,
    IReadOnlyList<string> ChildIds,
    IReadOnlyList<string> SucceededChildIds,
    IReadOnlyList<string> FailedChildIds,
    bool WakeEmitted,
    bool IsEarlyUnreachableWake,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? TriggeredAtUtc = null);
