namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Configurable per-process resource, I/O, and output bounds enforced by a hosting backend.
/// </summary>
public sealed record ProcessResourceLimits
{
    /// <summary>Gets the optional soft memory threshold in bytes (for example cgroup <c>memory.high</c>).</summary>
    public long? MemoryHighBytes { get; init; }

    /// <summary>Gets the optional hard memory limit in bytes (for example cgroup <c>memory.max</c>).</summary>
    public long? MemoryMaxBytes { get; init; }

    /// <summary>Gets the optional CPU quota expressed as a percentage of one core (100 = 1 full core).</summary>
    public int? CpuQuotaPercent { get; init; }

    /// <summary>Gets the optional maximum number of processes/threads in the containment group.</summary>
    public int? PidsMax { get; init; }

    /// <summary>Gets the optional open file descriptor limit (<c>RLIMIT_NOFILE</c>).</summary>
    public int? MaxOpenFiles { get; init; }

    /// <summary>Gets the optional maximum single-file write size in bytes (<c>RLIMIT_FSIZE</c>).</summary>
    public long? MaxFileSizeBytes { get; init; }

    /// <summary>Gets the optional maximum workspace disk footprint in bytes.</summary>
    public long? MaxWorkspaceBytes { get; init; }

    /// <summary>Gets the maximum allowed stdout line size in UTF-8 bytes.</summary>
    public int MaxStdoutLineBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>Gets the maximum allowed stderr line length in characters.</summary>
    public int MaxStderrLineChars { get; init; } = 64 * 1024;

    /// <summary>Gets the maximum cumulative output bytes permitted per turn.</summary>
    public int MaxTurnOutputBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>Gets a value indicating whether OS core dumps should be disabled for the child process.</summary>
    public bool DisableCoreDumps { get; init; } = true;
}
