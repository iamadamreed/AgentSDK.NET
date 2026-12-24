namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Snapshot of the latest observed quota utilization windows for a provider account.
/// </summary>
public sealed record AccountQuotaSnapshot
{
    /// <summary>Gets the optional five-hour rolling window utilization fraction in <c>[0, 1]</c>.</summary>
    public double? FiveHourUtilization { get; init; }

    /// <summary>Gets the optional UTC reset timestamp for the five-hour window.</summary>
    public DateTimeOffset? FiveHourResetsAtUtc { get; init; }

    /// <summary>Gets the optional seven-day rolling window utilization fraction in <c>[0, 1]</c>.</summary>
    public double? SevenDayUtilization { get; init; }

    /// <summary>Gets the optional UTC reset timestamp for the seven-day window.</summary>
    public DateTimeOffset? SevenDayResetsAtUtc { get; init; }

    /// <summary>Gets the optional provider-reported quota status string.</summary>
    public string? Status { get; init; }

    /// <summary>Gets the UTC timestamp when this quota snapshot was observed.</summary>
    public DateTimeOffset ObservedAtUtc { get; init; }
}
