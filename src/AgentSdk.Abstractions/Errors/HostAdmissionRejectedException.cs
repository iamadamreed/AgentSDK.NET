namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when the host admission controller rejects a process launch due to resource pressure or concurrency limits.
/// </summary>
/// <param name="reason">The human-readable rejection reason.</param>
/// <param name="retryAfter">The optional suggested delay before retrying admission.</param>
/// <param name="message">The human-readable error message.</param>
public sealed class HostAdmissionRejectedException(
    string reason,
    TimeSpan? retryAfter,
    string message)
    : AgentSdkException(AgentErrorCode.HostOverloaded, isTransient: true, message)
{
    /// <summary>Gets the admission rejection reason.</summary>
    public string Reason { get; } = reason;

    /// <summary>Gets the optional suggested retry delay.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
