namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Captures the active cooldown window and backoff state for a rate-limited account slot.
/// </summary>
/// <param name="BlockedUntilUtc">The UTC timestamp until which the account is excluded from selection.</param>
/// <param name="Reason">Optional diagnostic reason for the cooldown.</param>
/// <param name="BackoffLevel">The consecutive exponential backoff level.</param>
public sealed record AccountCooldownState(
    DateTimeOffset BlockedUntilUtc,
    string? Reason,
    int BackoffLevel);
