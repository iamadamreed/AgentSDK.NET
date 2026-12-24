using System.Diagnostics;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Resilience;

namespace AgentSdk.Hosting.Processes.Resilience;

/// <summary>
/// Thread-safe sliding-window crash-loop circuit breaker supporting fast-crash streak detection,
/// exponential cooldown backoff, and strict single-probe half-open recovery.
/// </summary>
public sealed class SlidingWindowCrashLoopBreaker : ICrashLoopBreaker
{
    private readonly CrashLoopBreakerOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CircuitEntry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="SlidingWindowCrashLoopBreaker"/> class.
    /// </summary>
    /// <param name="options">Optional breaker thresholds and backoff settings.</param>
    /// <param name="timeProvider">Optional clock used to evaluate windows and cooldowns.</param>
    public SlidingWindowCrashLoopBreaker(CrashLoopBreakerOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? new CrashLoopBreakerOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public CircuitState GetState(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out CircuitEntry? entry))
            {
                return CircuitState.Closed;
            }

            AdvanceOpenToHalfOpenIfElapsed(entry, key, now);
            return entry.State;
        }
    }

    /// <inheritdoc />
    public bool TryAcquireAttempt(string key, out CircuitLease? lease, out DateTimeOffset? retryAfterUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out CircuitEntry? entry))
            {
                entry = new CircuitEntry();
                _entries[key] = entry;
            }

            AdvanceOpenToHalfOpenIfElapsed(entry, key, now);

            switch (entry.State)
            {
                case CircuitState.Open:
                    lease = null;
                    retryAfterUtc = entry.OpenedUntilUtc;
                    return false;

                case CircuitState.HalfOpen:
                    if (entry.HalfOpenProbeInFlight)
                    {
                        lease = null;
                        retryAfterUtc = now + _options.InitialCooldown;
                        return false;
                    }

                    entry.HalfOpenProbeInFlight = true;
                    lease = new CircuitLease(key, entry.Generation, now, IsHalfOpenProbe: true);
                    retryAfterUtc = null;
                    return true;

                default:
                    lease = new CircuitLease(key, entry.Generation, now, IsHalfOpenProbe: false);
                    retryAfterUtc = null;
                    return true;
            }
        }
    }

    /// <inheritdoc />
    public void RecordOutcome(CircuitLease lease, bool succeeded, bool isFastCrash, bool countsAsFailure)
    {
        ArgumentNullException.ThrowIfNull(lease);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_entries.TryGetValue(lease.Key, out CircuitEntry? entry) || entry.Generation != lease.Generation)
            {
                return;
            }

            if (lease.IsHalfOpenProbe)
            {
                RecordHalfOpenOutcome(entry, lease.Key, succeeded, countsAsFailure, now);
                return;
            }

            RecordClosedOutcome(entry, lease.Key, succeeded, isFastCrash, countsAsFailure, now);
        }
    }

    private void RecordHalfOpenOutcome(
        CircuitEntry entry,
        string key,
        bool succeeded,
        bool countsAsFailure,
        DateTimeOffset now)
    {
        entry.HalfOpenProbeInFlight = false;

        if (succeeded)
        {
            entry.TripCount = 0;
            entry.ConsecutiveFastCrashes = 0;
            entry.Outcomes.Clear();
            entry.OpenedUntilUtc = null;
            TransitionState(entry, key, CircuitState.Closed);
            return;
        }

        if (countsAsFailure)
        {
            TripOpen(entry, key, now);
        }
    }

    private void RecordClosedOutcome(
        CircuitEntry entry,
        string key,
        bool succeeded,
        bool isFastCrash,
        bool countsAsFailure,
        DateTimeOffset now)
    {
        PruneExpiredOutcomes(entry, now);

        if (succeeded)
        {
            entry.ConsecutiveFastCrashes = 0;
            entry.Outcomes.Enqueue(new OutcomeSample(now, Failed: false));
            return;
        }

        if (!countsAsFailure)
        {
            return;
        }

        entry.Outcomes.Enqueue(new OutcomeSample(now, Failed: true));

        if (isFastCrash)
        {
            entry.ConsecutiveFastCrashes++;
            if (entry.ConsecutiveFastCrashes >= _options.FastCrashTripCount)
            {
                TripOpen(entry, key, now);
                return;
            }
        }
        else
        {
            entry.ConsecutiveFastCrashes = 0;
        }

        if (entry.Outcomes.Count >= _options.MinimumThroughput && ComputeFailureRate(entry) >= _options.FailureRateThreshold)
        {
            TripOpen(entry, key, now);
        }
    }

    private static void AdvanceOpenToHalfOpenIfElapsed(CircuitEntry entry, string key, DateTimeOffset now)
    {
        if (entry.State == CircuitState.Open && entry.OpenedUntilUtc is DateTimeOffset until && now >= until)
        {
            entry.HalfOpenProbeInFlight = false;
            TransitionState(entry, key, CircuitState.HalfOpen);
        }
    }

    private void TripOpen(CircuitEntry entry, string key, DateTimeOffset now)
    {
        entry.TripCount++;
        entry.ConsecutiveFastCrashes = 0;
        entry.HalfOpenProbeInFlight = false;
        entry.OpenedUntilUtc = now + ComputeCooldown(entry.TripCount);
        TransitionState(entry, key, CircuitState.Open);
    }

    private TimeSpan ComputeCooldown(int tripCount)
    {
        double multiplier = Math.Pow(_options.BackoffMultiplier, Math.Max(0, tripCount - 1));
        double scaledTicks = _options.InitialCooldown.Ticks * multiplier;
        long maxTicks = _options.MaxCooldown.Ticks;
        if (double.IsNaN(scaledTicks) || scaledTicks >= maxTicks)
        {
            return _options.MaxCooldown;
        }

        long clampedTicks = Math.Max(_options.InitialCooldown.Ticks, (long)scaledTicks);
        return TimeSpan.FromTicks(clampedTicks);
    }

    private void PruneExpiredOutcomes(CircuitEntry entry, DateTimeOffset now)
    {
        DateTimeOffset cutoff = now - _options.SlidingWindow;
        while (entry.Outcomes.Count > 0 && entry.Outcomes.Peek().TimestampUtc < cutoff)
        {
            entry.Outcomes.Dequeue();
        }
    }

    private static double ComputeFailureRate(CircuitEntry entry)
    {
        int failures = 0;
        foreach (OutcomeSample sample in entry.Outcomes)
        {
            if (sample.Failed)
            {
                failures++;
            }
        }

        return (double)failures / entry.Outcomes.Count;
    }

    private static void TransitionState(CircuitEntry entry, string key, CircuitState newState)
    {
        if (entry.State == newState)
        {
            return;
        }

        entry.State = newState;
        entry.Generation++;

        TagList tags = new()
        {
            { AgentSdkDiagnostics.CircuitBreakerNameTag, key },
            { AgentSdkDiagnostics.CircuitBreakerStateTag, newState.ToString() },
        };
        AgentSdkDiagnostics.CircuitBreakerTransitions.Add(1, tags);
    }

    private readonly record struct OutcomeSample(DateTimeOffset TimestampUtc, bool Failed);

    private sealed class CircuitEntry
    {
        public CircuitState State { get; set; }
        public long Generation { get; set; } = 1;
        public DateTimeOffset? OpenedUntilUtc { get; set; }
        public int TripCount { get; set; }
        public int ConsecutiveFastCrashes { get; set; }
        public bool HalfOpenProbeInFlight { get; set; }
        public Queue<OutcomeSample> Outcomes { get; } = new();
    }
}
