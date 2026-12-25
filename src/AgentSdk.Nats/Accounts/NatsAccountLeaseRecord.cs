namespace AgentSdk.Nats.Accounts;

/// <summary>
/// Lease payload stored in <c>&lt;P&gt;_LEASES</c> for distributed account, OAuth, and execution mutexes.
/// </summary>
/// <param name="Key">Sanitized KV key identifying the leased resource.</param>
/// <param name="OwnerId">Identifier of the worker or caller currently holding the lease.</param>
/// <param name="LeaseToken">Unique fencing token minted for this lease acquisition.</param>
/// <param name="AcquiredAtUtc">UTC timestamp when the lease was originally acquired.</param>
/// <param name="ExpiresAtUtc">UTC timestamp when the lease is expected to expire unless renewed.</param>
/// <param name="Metadata">Optional non-secret diagnostic metadata attached to the lease.</param>
public sealed record NatsAccountLeaseRecord(
    string Key,
    string OwnerId,
    string LeaseToken,
    DateTimeOffset AcquiredAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string? Metadata = null);
