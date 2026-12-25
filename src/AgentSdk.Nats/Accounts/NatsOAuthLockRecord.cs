namespace AgentSdk.Nats.Accounts;

/// <summary>
/// Distributed OAuth refresh lock metadata stored inside <see cref="NatsAccountLeaseRecord.Metadata"/>
/// for <c>oauth.lock.&lt;provider&gt;.&lt;accountId&gt;</c> leases on <c>&lt;P&gt;_LEASES</c>.
/// </summary>
/// <param name="Provider">Harness provider identifier string.</param>
/// <param name="AccountId">Account slot identifier string.</param>
/// <param name="OwnerId">Identifier of the worker or caller holding the refresh lock.</param>
/// <param name="ObservedVersionTag">Credential version tag observed when the lock was acquired.</param>
/// <param name="AcquiredAtUtc">UTC timestamp when the refresh lock was acquired.</param>
public sealed record NatsOAuthLockRecord(
    string Provider,
    string AccountId,
    string OwnerId,
    string? ObservedVersionTag,
    DateTimeOffset AcquiredAtUtc);
