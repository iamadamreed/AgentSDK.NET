namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Minimal abstraction for executing toolchain version probes without depending on process hosting internals.
/// Callers typically adapt this interface to <c>IProcessHost</c>.
/// </summary>
public interface ICommandProbeRunner
{
    /// <summary>
    /// Runs an executable with the supplied arguments and captures its exit code and standard output.
    /// </summary>
    /// <param name="executable">The executable name or resolved path.</param>
    /// <param name="args">Arguments passed to the executable.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The process exit code and captured standard output.</returns>
    Task<(int ExitCode, string Stdout)> RunAsync(
        string executable,
        IReadOnlyList<string> args,
        CancellationToken ct = default);
}
