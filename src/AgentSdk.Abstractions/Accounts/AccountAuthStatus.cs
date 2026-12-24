using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Reports the authentication state discovered for a provider account slot.
/// </summary>
/// <param name="Provider">The harness provider identifier.</param>
/// <param name="AccountId">The account slot identifier.</param>
/// <param name="LoggedIn">Whether valid login credentials are present.</param>
/// <param name="AuthMethod">Optional authentication method descriptor reported by the provider.</param>
/// <param name="ExpiresAtUtc">Optional UTC expiration timestamp of the active credential.</param>
/// <param name="Detail">Optional non-secret diagnostic detail.</param>
public sealed record AccountAuthStatus(
    AgentProviderId Provider,
    AccountId AccountId,
    bool LoggedIn,
    string? AuthMethod,
    DateTimeOffset? ExpiresAtUtc,
    string? Detail = null);
