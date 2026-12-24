namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Describes the terminal exit state of a supervised child process.
/// </summary>
/// <param name="ExitCode">The optional OS exit code.</param>
/// <param name="Reason">The classified exit reason.</param>
/// <param name="StderrTail">Bounded tail of captured standard error output.</param>
public sealed record ProcessExitInfo(
    int? ExitCode,
    ProcessExitReason Reason,
    string StderrTail)
{
    /// <summary>Gets the optional OS signal name that terminated the process.</summary>
    public string? Signal { get; init; }

    /// <summary>Gets the optional UTC timestamp when the process exited.</summary>
    public DateTimeOffset? ExitedAtUtc { get; init; }

    /// <summary>Gets the optional total CPU time consumed by the process.</summary>
    public TimeSpan? TotalProcessorTime { get; init; }

    /// <summary>Gets the optional peak resident memory usage in bytes.</summary>
    public long? PeakMemoryBytes { get; init; }
}
