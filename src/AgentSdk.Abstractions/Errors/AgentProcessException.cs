using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when a supervised agent process exits unexpectedly.
/// </summary>
/// <param name="exitCode">The optional OS exit code.</param>
/// <param name="stderr">The captured stderr tail.</param>
/// <param name="reason">The classified exit reason.</param>
/// <param name="message">The failure message.</param>
public sealed class AgentProcessException(
    int? exitCode,
    string stderr,
    ProcessExitReason reason,
    string message)
    : AgentSdkException(
        AgentErrorCode.ProcessFailed,
        isTransient: reason is ProcessExitReason.Crash or ProcessExitReason.Oom,
        message)
{
    /// <summary>Gets the optional OS exit code.</summary>
    public int? ExitCode { get; } = exitCode;

    /// <summary>Gets the captured stderr tail text.</summary>
    public string Stderr { get; } = stderr;

    /// <summary>Gets the classified process exit reason.</summary>
    public ProcessExitReason Reason { get; } = reason;
}
