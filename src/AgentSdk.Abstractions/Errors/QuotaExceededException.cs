using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when a provider account exhausts its rate-limit or quota window.
/// </summary>
/// <param name="provider">The harness provider identifier.</param>
/// <param name="accountId">The exhausted account slot identifier.</param>
/// <param name="limitingWindow">The optional window name (for example <c>"5h"</c>).</param>
/// <param name="resetsAtUtc">The optional UTC reset timestamp.</param>
/// <param name="message">The failure message.</param>
public sealed class QuotaExceededException(
    AgentProviderId provider,
    AccountId accountId,
    string? limitingWindow,
    DateTimeOffset? resetsAtUtc,
    string message)
    : AgentSdkException(AgentErrorCode.QuotaExceeded, isTransient: true, message)
{
    /// <summary>Gets the provider identifier.</summary>
    public AgentProviderId Provider { get; } = provider;

    /// <summary>Gets the exhausted account identifier.</summary>
    public AccountId AccountId { get; } = accountId;

    /// <summary>Gets the optional limiting window label.</summary>
    public string? LimitingWindow { get; } = limitingWindow;

    /// <summary>Gets the optional UTC reset time.</summary>
    public DateTimeOffset? ResetsAtUtc { get; } = resetsAtUtc;
}
