namespace AgentSdk.Abstractions.Accounts;

/// <summary>
/// Result returned by a single-flight OAuth refresh operation.
/// </summary>
/// <param name="Status">The refresh outcome classification.</param>
/// <param name="Material">The resulting authentication material when available.</param>
/// <param name="ErrorMessage">Optional diagnostic error message when the refresh did not succeed.</param>
public sealed record OAuthRefreshResult(
    OAuthRefreshStatus Status,
    AccountAuthMaterial? Material,
    string? ErrorMessage = null);
