using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when an operation targets an unknown session identifier.
/// </summary>
/// <param name="sessionId">The missing session identifier.</param>
public sealed class SessionNotFoundException(SessionId sessionId)
    : AgentSdkException(
        AgentErrorCode.SessionNotFound,
        isTransient: false,
        $"Session '{sessionId}' was not found.")
{
    /// <summary>Gets the missing session identifier.</summary>
    public SessionId SessionId { get; } = sessionId;
}
