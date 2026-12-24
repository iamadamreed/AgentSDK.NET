namespace AgentSdk.Nats.Serialization;

/// <summary>
/// Distributed quota cooldown record stored in <c>&lt;P&gt;_META</c> for fleet-wide account coordination.
/// </summary>
/// <param name="Provider">Provider identifier string.</param>
/// <param name="AccountId">Account identifier string.</param>
/// <param name="ResetsAtUtc">Absolute UTC timestamp when the quota window resets.</param>
/// <param name="RecordedAtUtc">UTC timestamp when this record was written.</param>
public sealed record NatsQuotaRecord(
    string Provider,
    string AccountId,
    DateTimeOffset ResetsAtUtc,
    DateTimeOffset RecordedAtUtc);
