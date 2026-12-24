using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Actively probes current quota utilization for a provider account slot.
/// </summary>
public interface IQuotaProbe
{
    /// <summary>
    /// Probes quota windows for the specified provider account.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="accountId">The account slot identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>One or more quota observations reported by the probe.</returns>
    Task<IReadOnlyList<QuotaObservedEvent>> ProbeQuotaAsync(
        AgentProviderId provider,
        AccountId accountId,
        CancellationToken ct = default);
}
