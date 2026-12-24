using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Actively probes login and credential status for a provider account slot.
/// </summary>
public interface IAccountAuthProbe
{
    /// <summary>
    /// Probes the current authentication status of the specified provider account.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="accountId">The account slot identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The observed authentication status.</returns>
    Task<AccountAuthStatus> ProbeAuthStatusAsync(
        AgentProviderId provider,
        AccountId accountId,
        CancellationToken ct = default);
}
