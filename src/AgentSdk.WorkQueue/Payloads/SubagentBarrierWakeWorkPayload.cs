namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// Typed work-item payload waking a parent session when a parallel subagent barrier reaches its join condition.
/// </summary>
/// <param name="FailedChildIds">Identifiers of parallel children that failed.</param>
/// <param name="GroupId">Parallel barrier group identifier.</param>
/// <param name="IsEarlyUnreachableWake">Whether the barrier woke early because the join quorum became unreachable.</param>
/// <param name="JoinPolicy">Join policy configured for the parallel group.</param>
/// <param name="ParentSessionId">Parent session identifier to wake.</param>
/// <param name="RequiredCount">Number of successful children required by the join policy.</param>
/// <param name="SucceededChildIds">Identifiers of parallel children that succeeded.</param>
/// <param name="TotalCount">Total number of children in the parallel group.</param>
public sealed record SubagentBarrierWakeWorkPayload(
    IReadOnlyList<string> FailedChildIds,
    string GroupId,
    bool IsEarlyUnreachableWake,
    string JoinPolicy,
    string ParentSessionId,
    int RequiredCount,
    IReadOnlyList<string> SucceededChildIds,
    int TotalCount);
