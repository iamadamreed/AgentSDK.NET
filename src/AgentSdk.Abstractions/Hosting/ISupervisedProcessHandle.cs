namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Represents a running supervised child process managed by a holder supporting lease renewal, replay, and detachment.
/// </summary>
public interface ISupervisedProcessHandle : IProcessHandle
{
    /// <summary>Gets the stable OS-level identity of the supervised child process.</summary>
    ProcessIdentity Identity { get; }

    /// <summary>Gets the UTC timestamp when the current parent supervision lease expires.</summary>
    DateTimeOffset LeaseExpiresAtUtc { get; }

    /// <summary>
    /// Streams numbered stderr lines strictly after <paramref name="afterLine"/>.
    /// </summary>
    /// <param name="afterLine">Last already-processed stderr line number.</param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<TimestampedLine> ReadStderrLinesAsync(ulong afterLine = 0, CancellationToken ct = default);

    /// <summary>
    /// Renews the parent supervision lease and returns the updated expiration timestamp.
    /// </summary>
    /// <param name="extension">Optional lease extension duration overriding the host default.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<DateTimeOffset> RenewLeaseAsync(TimeSpan? extension = null, CancellationToken ct = default);

    /// <summary>
    /// Detaches from the holder without terminating the underlying supervised child process.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    Task DetachAsync(CancellationToken ct = default);
}
