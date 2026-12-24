namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Identifies the authentication material representation for a provider account slot.
/// </summary>
public enum AccountAuthKind
{
    /// <summary>A static OAuth bearer or session token delivered in memory or via file descriptor.</summary>
    StaticOAuthToken = 1,

    /// <summary>A provider API key delivered in memory or via file descriptor.</summary>
    ApiKey = 2,

    /// <summary>A standalone credential file referenced by the harness CLI.</summary>
    AuthFile = 3,

    /// <summary>An SDK-managed profile directory containing provider login state.</summary>
    ManagedProfileDirectory = 4,

    /// <summary>An external executable command that yields a short-lived token on demand.</summary>
    ExternalTokenCommand = 5,

    /// <summary>Ambient cloud application default credentials.</summary>
    ApplicationDefaultCredentials = 6,
}
