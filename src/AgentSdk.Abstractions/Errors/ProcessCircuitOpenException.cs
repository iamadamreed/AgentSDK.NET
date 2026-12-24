namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when launching a process is blocked because its crash-loop circuit breaker is open.
/// </summary>
/// <param name="key">The open circuit key.</param>
/// <param name="retryAfterUtc">The optional UTC timestamp when the circuit may transition to half-open.</param>
/// <param name="message">The human-readable error message.</param>
public sealed class ProcessCircuitOpenException(
    string key,
    DateTimeOffset? retryAfterUtc,
    string message)
    : AgentSdkException(AgentErrorCode.CircuitOpen, isTransient: true, message)
{
    /// <summary>Gets the open circuit partition key.</summary>
    public string Key { get; } = key;

    /// <summary>Gets the optional UTC timestamp after which a retry probe may be allowed.</summary>
    public DateTimeOffset? RetryAfterUtc { get; } = retryAfterUtc;
}
