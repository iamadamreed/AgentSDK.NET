namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when a stage gate fails terminally or rejects advancement.
/// </summary>
/// <param name="gateName">The failing gate name.</param>
/// <param name="message">The failure description.</param>
public sealed class GateFailedException(string gateName, string message)
    : AgentSdkException(AgentErrorCode.GateFailed, isTransient: false, $"Gate '{gateName}' failed: {message}")
{
    /// <summary>Gets the failing gate name.</summary>
    public string GateName { get; } = gateName;
}
