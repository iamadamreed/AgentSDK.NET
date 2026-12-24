namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Configuration options controlling account selection, cooldowns, and launch reservation behavior.
/// </summary>
public sealed record AccountPoolOptions
{
    /// <summary>Gets the soft utilization fraction in <c>[0, 1]</c> above which the pool prefers less-loaded accounts.</summary>
    public double SoftUtilizationThreshold { get; init; } = 0.80;

    /// <summary>Gets the default cooldown duration applied when no explicit reset timestamp is known.</summary>
    public TimeSpan DefaultCooldownDuration { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets the maximum random jitter added when recovering from a quota reset timestamp.</summary>
    public TimeSpan ResetRecoveryJitterMax { get; init; } = TimeSpan.Zero;

    /// <summary>Gets the optional maximum number of concurrent sessions permitted per account.</summary>
    public int? MaxConcurrentSessionsPerAccount { get; init; }

    /// <summary>Gets the timeout after which an unconfirmed in-flight launch reservation expires.</summary>
    public TimeSpan InFlightLaunchReservationTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
