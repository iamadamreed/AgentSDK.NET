namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Describes the outcome of a coordinated OAuth token refresh attempt.
/// </summary>
public enum OAuthRefreshStatus
{
    /// <summary>A new token was obtained and committed.</summary>
    Refreshed = 1,

    /// <summary>An already-refreshed credential version written by another caller was adopted.</summary>
    AdoptedExisting = 2,

    /// <summary>The refresh failed before sending an irreversible request over the wire.</summary>
    PreWireFailed = 3,

    /// <summary>The refresh outcome could not be determined; manual intervention or reset is required.</summary>
    OutcomeUnknown = 4,
}
