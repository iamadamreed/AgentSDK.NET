using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.WorkQueue.Governance;

/// <summary>
/// Atomic governance ledger snapshot shared across all workers executing a root run tree.
/// </summary>
public sealed record GovernanceRunState
{
    /// <summary>Gets the root run identifier owning this ledger entry.</summary>
    public required RunId RootRunId { get; init; }

    /// <summary>Gets the remaining USD budget available to allocate across descendants.</summary>
    public decimal RemainingBudgetUsd { get; init; }

    /// <summary>Gets the cumulative completed turns charged to this root run.</summary>
    public int SpentTurns { get; init; }

    /// <summary>Gets the maximum allowed delegation depth.</summary>
    public int MaxDepth { get; init; } = 3;

    /// <summary>Gets the maximum allowed concurrent child fan-out per parent session.</summary>
    public int MaxFanOut { get; init; } = 8;

    /// <summary>Gets active child session counts keyed by parent session identifier.</summary>
    public IReadOnlyDictionary<string, int> ActiveChildrenByParent { get; init; }
        = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>Gets cumulative inter-agent hop counts keyed by session identifier.</summary>
    public IReadOnlyDictionary<string, int> HopCountBySession { get; init; }
        = new Dictionary<string, int>(StringComparer.Ordinal);

    /// <summary>Gets a value indicating whether the root run has been cancelled.</summary>
    public bool IsCancelled { get; init; }

    /// <summary>Gets the optional cancellation reason.</summary>
    public string? CancelReason { get; init; }

    /// <summary>Gets the optimistic-concurrency revision number.</summary>
    public ulong Revision { get; init; }

    /// <summary>Gets the UTC timestamp when this ledger record was last updated.</summary>
    public DateTimeOffset UpdatedAtUtc { get; init; }
}
