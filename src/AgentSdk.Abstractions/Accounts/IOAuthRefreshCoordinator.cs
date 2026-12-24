using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Coordinates single-flight OAuth credential refreshes per provider account to prevent refresh-token races.
/// </summary>
public interface IOAuthRefreshCoordinator
{
    /// <summary>
    /// Executes or joins a single-flight refresh operation for the specified provider account.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="accountId">The account slot identifier.</param>
    /// <param name="refreshAction">The refresh delegate receiving the latest known credential material.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The outcome of the coordinated refresh attempt.</returns>
    Task<OAuthRefreshResult> RefreshSingleFlightAsync(
        AgentProviderId provider,
        AccountId accountId,
        Func<AccountAuthMaterial?, CancellationToken, Task<OAuthRefreshResult>> refreshAction,
        CancellationToken ct = default);

    /// <summary>
    /// Clears a latched <see cref="OAuthRefreshStatus.OutcomeUnknown"/> state so subsequent refresh attempts can proceed.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="accountId">The account slot identifier.</param>
    void ResetUnknownOutcome(AgentProviderId provider, AccountId accountId);
}
