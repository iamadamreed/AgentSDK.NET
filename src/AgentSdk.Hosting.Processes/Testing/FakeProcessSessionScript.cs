using System.Text;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Testing;

/// <summary>
/// Scripted specification controlling how a <see cref="ScriptedProcessHandle"/> behaves
/// during deterministic unit and integration tests.
/// </summary>
public sealed class FakeProcessSessionScript
{
    /// <summary>Gets an optional fixed process identifier reported by the scripted handle.</summary>
    public int? ProcessId { get; init; }

    /// <summary>Gets stdout lines emitted immediately upon launch (excluding trailing newline).</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> InitialStdoutLines { get; init; } = [];

    /// <summary>Gets stderr lines emitted immediately upon launch.</summary>
    public IReadOnlyList<string> InitialStderrLines { get; init; } = [];

    /// <summary>
    /// Gets an optional callback invoked for each line written to stdin, returning zero or more stdout lines.
    /// </summary>
    public Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<IReadOnlyList<ReadOnlyMemory<byte>>>>? StdinResponder { get; init; }

    /// <summary>Gets the controlled process exit code.</summary>
    public int? ExitCode { get; init; }

    /// <summary>Gets the controlled process exit reason.</summary>
    public ProcessExitReason ExitReason { get; init; } = ProcessExitReason.Normal;

    /// <summary>Gets an optional explicit stderr tail returned on exit (defaults to joined emitted stderr lines).</summary>
    public string? StderrTail { get; init; }

    /// <summary>Gets a value indicating whether the process exits automatically after emitting initial output.</summary>
    public bool ExitAfterInitialOutput { get; init; } = true;

    /// <summary>Gets a value indicating whether <see cref="ProcessSignal.Terminate"/> or <see cref="ProcessSignal.Kill"/> completes the process.</summary>
    public bool CompleteOnSignal { get; init; } = true;

    /// <summary>Gets a value indicating whether <see cref="FakeProcessHost.TryReattachAsync"/> can return this handle.</summary>
    public bool AllowReattach { get; init; }

    /// <summary>Gets an optional simulated delay before exiting after initial output is emitted.</summary>
    public TimeSpan? ExitDelay { get; init; }

    /// <summary>
    /// Encodes a string as UTF-8 bytes for use in <see cref="InitialStdoutLines"/> or responder callbacks.
    /// </summary>
    /// <param name="line">The line text excluding any trailing newline.</param>
    /// <returns>The UTF-8 byte sequence.</returns>
    public static ReadOnlyMemory<byte> Utf8(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return Encoding.UTF8.GetBytes(line);
    }
}
