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
    string StderrTail);
