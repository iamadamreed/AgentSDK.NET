namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Result of evaluating whether a host may admit a new supervised process launch.
/// </summary>
/// <param name="Admitted">Whether the process launch is allowed to proceed.</param>
/// <param name="RejectionReason">The human-readable rejection reason when <paramref name="Admitted"/> is <see langword="false"/>.</param>
/// <param name="RetryAfter">The optional suggested delay before retrying admission.</param>
public sealed record AdmissionDecision(
    bool Admitted,
    string? RejectionReason = null,
    TimeSpan? RetryAfter = null)
{
    /// <summary>Gets a shared decision instance indicating the launch is admitted.</summary>
    public static AdmissionDecision Allow { get; } = new(true);

    /// <summary>
    /// Creates a rejected admission decision with the specified reason and optional retry hint.
    /// </summary>
    /// <param name="reason">The reason admission was denied.</param>
    /// <param name="retryAfter">The optional suggested retry delay.</param>
    public static AdmissionDecision Deny(string reason, TimeSpan? retryAfter = null) =>
        new(false, reason, retryAfter);
}
