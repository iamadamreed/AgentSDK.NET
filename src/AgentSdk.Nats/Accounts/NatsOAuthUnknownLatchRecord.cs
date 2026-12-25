namespace AgentSdk.Nats.Accounts;

/// <summary>
/// Persistent fail-closed latch stored in <c>&lt;P&gt;_META</c> under
/// <c>oauth.unknown.&lt;provider&gt;.&lt;accountId&gt;</c> after an ambiguous post-wire OAuth refresh outcome.
/// </summary>
/// <param name="Provider">Harness provider identifier string.</param>
/// <param name="AccountId">Account slot identifier string.</param>
/// <param name="Reason">Diagnostic explanation describing why the refresh outcome is unknown.</param>
/// <param name="OwnerId">Identifier of the worker or caller that observed the unknown outcome.</param>
/// <param name="LatchedAtUtc">UTC timestamp when the fail-closed latch was persisted.</param>
public sealed record NatsOAuthUnknownLatchRecord(
    string Provider,
    string AccountId,
    string Reason,
    string OwnerId,
    DateTimeOffset LatchedAtUtc);
