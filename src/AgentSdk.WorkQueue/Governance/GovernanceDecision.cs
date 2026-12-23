namespace AgentSdk.WorkQueue.Governance;

/// <summary>
/// Result of a governance authorization check for a message or subagent spawn.
/// </summary>
/// <param name="Allowed">Whether the operation is permitted.</param>
/// <param name="DenialReason">Optional explanation when <paramref name="Allowed"/> is <see langword="false"/>.</param>
public sealed record GovernanceDecision(bool Allowed, string? DenialReason = null)
{
    /// <summary>
    /// Gets a shared permitted decision instance.
    /// </summary>
    public static GovernanceDecision Permit { get; } = new(true);

    /// <summary>
    /// Creates a denied decision with the specified reason.
    /// </summary>
    /// <param name="reason">Non-empty explanation for the denial.</param>
    /// <returns>A denied <see cref="GovernanceDecision"/>.</returns>
    public static GovernanceDecision Deny(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(false, reason);
    }
}
