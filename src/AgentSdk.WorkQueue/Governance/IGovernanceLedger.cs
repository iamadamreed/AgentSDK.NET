using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.WorkQueue.Governance;

/// <summary>
/// Persists atomic cross-host governance state (budgets, depths, fan-out counts, hop counters, and cancellations).
/// </summary>
public interface IGovernanceLedger
{
    /// <summary>Retrieves the current governance state for <paramref name="rootRunId"/>, if initialized.</summary>
    Task<GovernanceRunState?> TryGetAsync(RunId rootRunId, CancellationToken ct = default);

    /// <summary>Initializes a root run governance entry if it does not already exist.</summary>
    Task<GovernanceRunState> GetOrCreateAsync(
        RunId rootRunId,
        decimal initialBudgetUsd,
        int maxDepth = 3,
        int maxFanOut = 8,
        CancellationToken ct = default);

    /// <summary>
    /// Atomically reserves a child spawn budget and increments the parent's active child count.
    /// </summary>
    Task<GovernanceDecision> TryReserveSpawnAsync(
        RunId rootRunId,
        SessionId parentSessionId,
        int currentDepth,
        decimal requestedBudgetUsd,
        CancellationToken ct = default);

    /// <summary>Decrements the parent's active child count when a child finishes or terminates.</summary>
    Task ReleaseChildAsync(RunId rootRunId, SessionId parentSessionId, CancellationToken ct = default);

    /// <summary>Increments and returns the updated hop count for <paramref name="sessionId"/>.</summary>
    Task<int> IncrementHopCountAsync(RunId rootRunId, SessionId sessionId, CancellationToken ct = default);

    /// <summary>Resets the hop count for <paramref name="sessionId"/> when authorized by a human or stage transition.</summary>
    Task ResetHopCountAsync(RunId rootRunId, SessionId sessionId, CancellationToken ct = default);

    /// <summary>Marks the root run cancelled and broadcasts cancellation to descendant sessions.</summary>
    Task CancelRunAsync(RunId rootRunId, string reason, CancellationToken ct = default);
}
