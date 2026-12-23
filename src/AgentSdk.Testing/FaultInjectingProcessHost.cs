using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Testing;

/// <summary>
/// Decorates an <see cref="IProcessHost"/> to inject deterministic launch faults and delays for chaos and retry tests.
/// </summary>
/// <remarks>
/// <para>
/// Wrap any <see cref="IProcessHost"/> (for example <c>LocalProcessHost</c> or an in-memory host)
/// to simulate transient startup errors, slow process spawns, and retry exhaustion. On each
/// <see cref="LaunchAsync"/> call, cancellation is checked first, <see cref="LaunchCount"/> is
/// incremented atomically (producing a 1-based attempt number), any positive
/// <see cref="LaunchDelay"/> is awaited through the supplied <see cref="TimeProvider"/>, and
/// <see cref="LaunchFaultFactory"/> is evaluated before delegating to the inner host.
/// </para>
/// <para>
/// Pass a deterministic <see cref="TimeProvider"/> (such as <c>FakeTimeProvider</c>) to exercise
/// launch delays and timeouts without wall-clock sleeps. <see cref="TryReattachAsync"/> delegates
/// directly to the inner host without incrementing <see cref="LaunchCount"/> or injecting faults.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// FaultInjectingProcessHost host = new(
///     innerHost,
///     launchFaultFactory: (_, attempt) =&gt; attempt == 1 ? new IOException("transient failure") : null);
/// </code>
/// </example>
public sealed class FaultInjectingProcessHost : IProcessHost
{
    private readonly IProcessHost _inner;
    private readonly TimeProvider _timeProvider;
    private int _launchCount;

    /// <summary>
    /// Initializes a new instance of <see cref="FaultInjectingProcessHost"/>.
    /// </summary>
    /// <param name="inner">The underlying process host to delegate non-faulted calls to.</param>
    /// <param name="launchFaultFactory">Optional factory returning an exception to throw for a given launch request and 1-based attempt number.</param>
    /// <param name="launchDelay">Optional artificial delay applied before launching, driven by <paramref name="timeProvider"/>.</param>
    /// <param name="timeProvider">Optional clock used for artificial delays.</param>
    public FaultInjectingProcessHost(
        IProcessHost inner,
        Func<ProcessLaunchRequest, int, Exception?>? launchFaultFactory = null,
        TimeSpan? launchDelay = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(inner);

        _inner = inner;
        LaunchFaultFactory = launchFaultFactory;
        LaunchDelay = launchDelay;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Gets or sets the optional fault factory evaluated on every <see cref="LaunchAsync"/> call.</summary>
    public Func<ProcessLaunchRequest, int, Exception?>? LaunchFaultFactory { get; set; }

    /// <summary>Gets or sets the optional artificial delay applied before each <see cref="LaunchAsync"/> call.</summary>
    public TimeSpan? LaunchDelay { get; set; }

    /// <summary>Gets the total number of <see cref="LaunchAsync"/> attempts observed by this decorator.</summary>
    public int LaunchCount => Volatile.Read(ref _launchCount);

    /// <inheritdoc />
    public async Task<IProcessHandle> LaunchAsync(ProcessLaunchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        int attempt = Interlocked.Increment(ref _launchCount);
        if (LaunchDelay is { } delay && delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
        }

        Exception? fault = LaunchFaultFactory?.Invoke(request, attempt);
        if (fault is not null)
        {
            throw fault;
        }

        return await _inner.LaunchAsync(request, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IProcessHandle?> TryReattachAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default)
    {
        return _inner.TryReattachAsync(sessionId, agentEpoch, ct);
    }
}
