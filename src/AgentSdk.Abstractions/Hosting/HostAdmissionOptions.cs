namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Host-level resource thresholds controlling whether new agent processes may be spawned.
/// </summary>
public sealed record HostAdmissionOptions
{
    /// <summary>Gets the maximum number of concurrently active supervised processes allowed on the host.</summary>
    public int MaxConcurrentProcesses { get; init; } = 32;

    /// <summary>Gets the maximum fraction of host memory load permitted before rejecting new launches (0.0 to 1.0).</summary>
    public double MaxMemoryLoadRatio { get; init; } = 0.85;

    /// <summary>Gets the minimum free disk space in bytes required in working and temp directories.</summary>
    public long MinFreeDiskBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>Gets the interval for caching host memory and disk probe results.</summary>
    public TimeSpan ProbeCacheInterval { get; init; } = TimeSpan.FromSeconds(2);
}
