using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Coordinates multi-account selection, concurrency leasing, quota tracking, and cooldown scheduling.
/// </summary>
public interface IAccountPool
{
    /// <summary>
    /// Registers an account slot for the specified provider if not already present.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="accountId">The account slot identifier.</param>
    /// <param name="initialStatus">The initial scheduling status for the account.</param>
    void RegisterAccount(
        AgentProviderId provider,
        AccountId accountId,
        AccountStatus initialStatus = AccountStatus.Ready);

    /// <summary>
    /// Attempts to acquire an account lease for the specified provider.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="preferredAccountId">An optional sticky or preferred account identifier.</param>
    /// <param name="excludedAccounts">Optional set of account identifiers to exclude from this attempt.</param>
    /// <param name="lease">When returning <see langword="true"/>, receives the acquired account lease.</param>
    /// <param name="earliestRetryAtUtc">When returning <see langword="false"/>, receives the earliest known cooldown reset time, if any.</param>
    /// <returns><see langword="true"/> if a lease was acquired; otherwise <see langword="false"/>.</returns>
    bool TryAcquire(
        AgentProviderId provider,
        AccountId? preferredAccountId,
        IReadOnlySet<AccountId>? excludedAccounts,
        out AccountLease? lease,
        out DateTimeOffset? earliestRetryAtUtc);

    /// <summary>
    /// Transitions an unconfirmed launch reservation lease to an active session lease.
    /// </summary>
    /// <param name="lease">The lease whose launch has started.</param>
    void ConfirmLaunchStarted(AccountLease lease);

    /// <summary>
    /// Releases a previously acquired account lease.
    /// </summary>
    /// <param name="lease">The lease to release.</param>
    void Release(AccountLease lease);

    /// <summary>
    /// Applies a provider quota observation to the corresponding account's quota and cooldown state.
    /// </summary>
    /// <param name="observation">The observed quota event.</param>
    void RecordQuotaObservation(QuotaObservedEvent observation);

    /// <summary>
    /// Places the specified account into cooldown until at least <paramref name="blockedUntilUtc"/>.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="accountId">The account slot identifier.</param>
    /// <param name="blockedUntilUtc">The UTC timestamp until which the account is blocked.</param>
    /// <param name="reason">Optional diagnostic reason for the cooldown.</param>
    void MarkCooldown(
        AgentProviderId provider,
        AccountId accountId,
        DateTimeOffset blockedUntilUtc,
        string? reason = null);

    /// <summary>
    /// Explicitly updates the scheduling status of the specified account.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="accountId">The account slot identifier.</param>
    /// <param name="status">The new scheduling status.</param>
    void SetAccountStatus(
        AgentProviderId provider,
        AccountId accountId,
        AccountStatus status);

    /// <summary>
    /// Returns a point-in-time snapshot of tracked accounts, optionally filtered by provider.
    /// </summary>
    /// <param name="provider">Optional provider filter.</param>
    /// <returns>The snapshot list of account pool entries.</returns>
    IReadOnlyList<AccountPoolEntry> GetSnapshot(AgentProviderId? provider = null);
}
