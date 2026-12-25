using System.Net.Sockets;
using AgentSdk.Abstractions.Errors;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace AgentSdk.Nats.Telemetry;

/// <summary>
/// Supervises a NATS subscription/pump delegate with exponential backoff, jitter, transient
/// disconnect recovery, optional re-hydration hooks, and lock-free reconnect/failure counters.
/// </summary>
public sealed class SupervisedNatsSubscriptionLoop
{
    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _maxDelay;
    private readonly double _backoffMultiplier;
    private readonly double _jitterFactor;
    private readonly int _maxConsecutiveFailures;
    private readonly TimeProvider _timeProvider;
    private readonly Func<double> _jitterSample;

    private long _reconnectCount;
    private long _failureCount;
    private long _rehydrateCount;
    private long _lastFailureUtcTicks;
    private string? _lastErrorMessage;

    /// <summary>
    /// Initializes a new instance of <see cref="SupervisedNatsSubscriptionLoop"/>.
    /// </summary>
    /// <param name="initialDelay">Initial retry delay before the first reconnect (default: 200 ms).</param>
    /// <param name="maxDelay">Maximum backoff delay cap (default: 30 s).</param>
    /// <param name="backoffMultiplier">Exponential backoff growth factor (<c>&gt;= 1.0</c>, default: 2.0).</param>
    /// <param name="jitterFactor">Symmetric jitter fraction in <c>[0.0, 1.0]</c> (default: 0.2).</param>
    /// <param name="maxConsecutiveFailures">Maximum consecutive transient failures before rethrowing (<c>0</c> = unlimited).</param>
    /// <param name="timeProvider">Optional clock and delay provider; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="jitterSample">Optional uniform sample generator returning values in <c>[0.0, 1.0]</c>.</param>
    public SupervisedNatsSubscriptionLoop(
        TimeSpan? initialDelay = null,
        TimeSpan? maxDelay = null,
        double backoffMultiplier = 2.0,
        double jitterFactor = 0.2,
        int maxConsecutiveFailures = 0,
        TimeProvider? timeProvider = null,
        Func<double>? jitterSample = null)
    {
        TimeSpan effectiveInitial = initialDelay ?? TimeSpan.FromMilliseconds(200);
        TimeSpan effectiveMax = maxDelay ?? TimeSpan.FromSeconds(30);

        if (effectiveInitial <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(initialDelay), effectiveInitial, "Initial delay must be greater than zero.");
        }

        if (effectiveMax < effectiveInitial)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelay), effectiveMax, "Max delay must be greater than or equal to initial delay.");
        }

        if (!double.IsFinite(backoffMultiplier) || backoffMultiplier < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(backoffMultiplier), backoffMultiplier, "Backoff multiplier must be finite and >= 1.0.");
        }

        if (!double.IsFinite(jitterFactor) || jitterFactor is < 0.0 or > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(jitterFactor), jitterFactor, "Jitter factor must be finite and within [0.0, 1.0].");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(maxConsecutiveFailures);

        _initialDelay = effectiveInitial;
        _maxDelay = effectiveMax;
        _backoffMultiplier = backoffMultiplier;
        _jitterFactor = jitterFactor;
        _maxConsecutiveFailures = maxConsecutiveFailures;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _jitterSample = jitterSample ?? Random.Shared.NextDouble;
    }

    /// <summary>Gets the total number of reconnect attempts scheduled after transient failures.</summary>
    public long ReconnectCount => Interlocked.Read(ref _reconnectCount);

    /// <summary>Gets the total number of transient failures observed by the supervisor loop.</summary>
    public long FailureCount => Interlocked.Read(ref _failureCount);

    /// <summary>Gets the total number of successful <c>onRehydrate</c> invocations executed.</summary>
    public long RehydrateCount => Interlocked.Read(ref _rehydrateCount);

    /// <summary>Gets the UTC timestamp of the most recent transient failure, if any.</summary>
    public DateTimeOffset? LastFailureAtUtc
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastFailureUtcTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>Gets the message from the most recent transient failure, if any.</summary>
    public string? LastErrorMessage => Volatile.Read(ref _lastErrorMessage);

    /// <summary>
    /// Executes <paramref name="subscribeAndPump"/> under supervision, retrying transient NATS and
    /// transport failures with exponential backoff and jitter and invoking <paramref name="onRehydrate"/>
    /// prior to each reconnect attempt.
    /// </summary>
    /// <param name="subscribeAndPump">Subscription and message-pumping delegate.</param>
    /// <param name="onRehydrate">Optional state re-hydration delegate executed before re-subscribing after a failure.</param>
    /// <param name="onRetryScheduled">Optional callback invoked when a retry is scheduled with <c>(exception, attempt, delay)</c>.</param>
    /// <param name="ct">Cancellation token stopping supervision cleanly.</param>
    public async Task RunAsync(
        Func<CancellationToken, Task> subscribeAndPump,
        Func<CancellationToken, Task>? onRehydrate = null,
        Action<Exception, int, TimeSpan>? onRetryScheduled = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(subscribeAndPump);

        int consecutiveFailures = 0;
        bool needsRehydrate = false;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (needsRehydrate && onRehydrate is not null)
                {
                    await onRehydrate(ct).ConfigureAwait(false);
                    Interlocked.Increment(ref _rehydrateCount);
                }

                needsRehydrate = false;
                await subscribeAndPump(ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (NatsException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ShouldRetry(ex, ct))
            {
                consecutiveFailures++;
                RecordFailure(ex);
                needsRehydrate = true;

                if (_maxConsecutiveFailures > 0 && consecutiveFailures >= _maxConsecutiveFailures)
                {
                    throw;
                }

                Interlocked.Increment(ref _reconnectCount);
                TimeSpan delay = ComputeDelay(consecutiveFailures);
                onRetryScheduled?.Invoke(ex, consecutiveFailures, delay);

                if (!await DelaySafelyAsync(delay, ct).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Computes the backoff delay with configured jitter for the given 1-based <paramref name="attempt"/>.
    /// </summary>
    /// <param name="attempt">1-based consecutive failure attempt number.</param>
    /// <returns>The bounded delay to wait before reconnecting.</returns>
    public TimeSpan ComputeDelay(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

        double baseMs = _initialDelay.TotalMilliseconds * Math.Pow(_backoffMultiplier, attempt - 1);
        double cappedMs = Math.Min(_maxDelay.TotalMilliseconds, baseMs);
        if (_jitterFactor > 0.0)
        {
            double sample = Math.Clamp(_jitterSample(), 0.0, 1.0);
            double signed = (sample * 2.0) - 1.0;
            cappedMs *= 1.0 + (signed * _jitterFactor);
            cappedMs = Math.Clamp(cappedMs, 0.0, _maxDelay.TotalMilliseconds);
        }

        return TimeSpan.FromMilliseconds(Math.Max(1.0, cappedMs));
    }

    /// <summary>
    /// Determines whether <paramref name="exception"/> represents a transient NATS disconnect or transport error.
    /// </summary>
    /// <param name="exception">The exception to classify.</param>
    /// <returns><see langword="true"/> when the exception should be retried; otherwise <see langword="false"/>.</returns>
    public static bool IsTransient(Exception exception)
    {
        if (exception is NatsJSApiException apiEx
            && apiEx.Error.Code is >= 400 and < 500 and not 408 and not 429)
        {
            return false;
        }

        return exception is
            NatsException
            or IOException
            or TimeoutException
            or SocketException
            or FabricUnavailableException;
    }

    private static bool ShouldRetry(Exception exception, CancellationToken ct) =>
        !ct.IsCancellationRequested
        && (exception is OperationCanceledException || IsTransient(exception));

    private void RecordFailure(Exception exception)
    {
        Interlocked.Increment(ref _failureCount);
        Interlocked.Exchange(ref _lastFailureUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
        Volatile.Write(ref _lastErrorMessage, exception.Message);
    }

    private async Task<bool> DelaySafelyAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
