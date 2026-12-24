namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Represents a running supervised child process owned by an <see cref="IProcessHost"/>.
/// </summary>
/// <remarks>
/// Hosts must drain stdout and stderr concurrently with process execution so full OS pipes cannot deadlock the child.
/// Stdout line numbers are monotonic and 1-based to support idempotent replay via <c>afterLine</c>.
/// </remarks>
public interface IProcessHandle : ILineWriter, IAsyncDisposable
{
    /// <summary>Gets the operating-system process identifier.</summary>
    int ProcessId { get; }

    /// <summary>Gets the optional UTC timestamp of the most recent stdout or stderr activity observed from the process.</summary>
    DateTimeOffset? LastIoActivityUtc => null;

    /// <summary>
    /// Streams numbered stdout lines strictly after <paramref name="afterLine"/>.
    /// </summary>
    /// <param name="afterLine">Last already-processed line number.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<TimestampedLine> ReadLinesAsync(ulong afterLine = 0, CancellationToken ct = default);

    /// <summary>
    /// Streams lines emitted on standard error.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<string> ReadStderrAsync(CancellationToken ct = default);

    /// <summary>
    /// Sends a platform-neutral signal to the child process.
    /// </summary>
    /// <param name="signal">The signal to deliver.</param>
    /// <param name="ct">Cancellation token.</param>
    Task SignalAsync(ProcessSignal signal, CancellationToken ct = default);

    /// <summary>
    /// Waits asynchronously for the process to exit and returns its classified exit info.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task<ProcessExitInfo> WaitForExitAsync(CancellationToken ct = default);
}
