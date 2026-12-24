namespace AgentSdk.Abstractions.Resilience;

/// <summary>
/// Protects the host from repeatedly spawning crashing agent processes by tripping per-key circuits.
/// </summary>
public interface ICrashLoopBreaker
{
    /// <summary>
    /// Gets the current state for the specified circuit key.
    /// </summary>
    /// <param name="key">The circuit partition key.</param>
    CircuitState GetState(string key);

    /// <summary>
    /// Attempts to acquire permission to start an operation for <paramref name="key"/>.
    /// </summary>
    /// <param name="key">The circuit partition key.</param>
    /// <param name="lease">The issued lease when admitted; otherwise <see langword="null"/>.</param>
    /// <param name="retryAfterUtc">The UTC timestamp when retrying may succeed if blocked.</param>
    bool TryAcquireAttempt(string key, out CircuitLease? lease, out DateTimeOffset? retryAfterUtc);

    /// <summary>
    /// Records the outcome of a previously admitted attempt.
    /// </summary>
    /// <param name="lease">The lease returned by <see cref="TryAcquireAttempt"/>.</param>
    /// <param name="succeeded">Whether the attempt succeeded.</param>
    /// <param name="isFastCrash">Whether the process crashed faster than the fast-crash threshold.</param>
    /// <param name="countsAsFailure">Whether an unsuccessful outcome counts toward tripping the breaker.</param>
    void RecordOutcome(CircuitLease lease, bool succeeded, bool isFastCrash, bool countsAsFailure);
}
