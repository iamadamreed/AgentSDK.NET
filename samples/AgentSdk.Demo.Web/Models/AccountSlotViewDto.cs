namespace AgentSdk.Demo.Web;

/// <summary>
/// Point-in-time view of a single provider account slot displayed in the Account Pool Lab.
/// </summary>
/// <param name="Provider">Harness provider identifier (for example <c>claude</c> or <c>grok</c>).</param>
/// <param name="AccountId">Account slot identifier within the provider pool.</param>
/// <param name="AuthModeLabel">Human-readable description of the slot's auth delivery mode.</param>
/// <param name="Status">Current scheduling status (<c>Ready</c>, <c>CoolingDown</c>, <c>Paused</c>, etc.).</param>
/// <param name="FiveHourPct">Effective five-hour rolling utilization percentage (<c>0</c>–<c>100</c>).</param>
/// <param name="SevenDayPct">Effective seven-day rolling utilization percentage (<c>0</c>–<c>100</c>).</param>
/// <param name="ActiveSessions">Count of active confirmed sessions leased to this slot.</param>
/// <param name="InFlightLaunches">Count of unconfirmed in-flight launch reservations on this slot.</param>
/// <param name="CooldownUntilUtc">UTC timestamp when an active cooldown expires, if cooling down.</param>
/// <param name="LastPickedAtUtc">UTC timestamp when the pool last selected this slot, if ever.</param>
public sealed record AccountSlotViewDto(
    string Provider,
    string AccountId,
    string AuthModeLabel,
    string Status,
    double FiveHourPct,
    double SevenDayPct,
    int ActiveSessions,
    int InFlightLaunches,
    DateTimeOffset? CooldownUntilUtc,
    DateTimeOffset? LastPickedAtUtc);
