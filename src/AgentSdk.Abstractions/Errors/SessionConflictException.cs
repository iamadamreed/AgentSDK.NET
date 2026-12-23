using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Errors;

/// <summary>
/// Raised when an optimistic concurrency check fails while appending session events or state.
/// </summary>
/// <param name="sessionId">The conflicted session identifier.</param>
/// <param name="message">The conflict description.</param>
public sealed class SessionConflictException(SessionId sessionId, string message)
    : AgentSdkException(AgentErrorCode.SessionConflict, isTransient: true, message)
{
    /// <summary>Gets the conflicted session identifier.</summary>
    public SessionId SessionId { get; } = sessionId;
}
