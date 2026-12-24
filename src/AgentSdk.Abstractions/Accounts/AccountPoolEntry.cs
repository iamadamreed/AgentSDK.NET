using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Immutable point-in-time view of an account slot tracked by an <see cref="IAccountPool"/>.
/// </summary>
public sealed record AccountPoolEntry
{
    /// <summary>Gets the harness provider identifier.</summary>
    public required AgentProviderId Provider { get; init; }

    /// <summary>Gets the account slot identifier.</summary>
    public required AccountId AccountId { get; init; }

    /// <summary>Gets the current scheduling status of the account.</summary>
    public AccountStatus Status { get; init; }

    /// <summary>Gets the count of active confirmed sessions leased to this account.</summary>
    public int ActiveSessions { get; init; }

    /// <summary>Gets the count of unconfirmed in-flight launch reservations for this account.</summary>
    public int InFlightLaunches { get; init; }

    /// <summary>Gets the latest observed quota snapshot, if any.</summary>
    public AccountQuotaSnapshot? Quota { get; init; }

    /// <summary>Gets the active cooldown state, if any.</summary>
    public AccountCooldownState? Cooldown { get; init; }

    /// <summary>Gets the UTC timestamp when this account was most recently picked by the pool.</summary>
    public DateTimeOffset? LastPickedAtUtc { get; init; }
}
