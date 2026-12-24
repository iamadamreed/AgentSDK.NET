namespace AgentSdk.Abstractions.Resilience;

/// <summary>
/// Configures thresholds and exponential cooldown behavior for <see cref="ICrashLoopBreaker"/>.
/// </summary>
public sealed record CrashLoopBreakerOptions
{
    /// <summary>Gets the rolling window over which failure rates are evaluated.</summary>
    public TimeSpan SlidingWindow { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets the minimum number of recorded outcomes within <see cref="SlidingWindow"/> before failure-rate tripping applies.</summary>
    public int MinimumThroughput { get; init; } = 3;

    /// <summary>Gets the failure ratio (0.0 to 1.0) that trips the circuit once <see cref="MinimumThroughput"/> is met.</summary>
    public double FailureRateThreshold { get; init; } = 0.5;

    /// <summary>Gets the lifetime threshold below which an exiting process is classified as a fast crash.</summary>
    public TimeSpan FastCrashThreshold { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Gets the number of consecutive fast crashes that immediately trip the circuit.</summary>
    public int FastCrashTripCount { get; init; } = 2;

    /// <summary>Gets the initial open-circuit cooldown duration.</summary>
    public TimeSpan InitialCooldown { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets the maximum open-circuit cooldown duration after exponential backoff.</summary>
    public TimeSpan MaxCooldown { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets the multiplier applied to the cooldown duration on repeated trips.</summary>
    public double BackoffMultiplier { get; init; } = 2.0;
}
