using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Sessions;

/// <summary>
/// Lightweight listing view of a persisted session.
/// </summary>
public sealed record SessionSummary
{
    /// <summary>Gets the session identifier.</summary>
    public required SessionId SessionId { get; init; }

    /// <summary>Gets the harness provider identifier.</summary>
    public required AgentProviderId Provider { get; init; }

    /// <summary>Gets the optional canonical agent slug.</summary>
    public string? AgentSlug { get; init; }

    /// <summary>Gets the current lifecycle state.</summary>
    public required SessionState State { get; init; }

    /// <summary>Gets total completed turns.</summary>
    public int CompletedTurns { get; init; }

    /// <summary>Gets the last durable sequence number.</summary>
    public ulong LastSequence { get; init; }

    /// <summary>Gets cumulative USD spend.</summary>
    public decimal TotalSpentUsd { get; init; }

    /// <summary>Gets the UTC timestamp of the last update.</summary>
    public DateTimeOffset UpdatedAtUtc { get; init; }
}
