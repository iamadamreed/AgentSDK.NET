using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.WorkQueue.Governance;

/// <summary>
/// Tracks parent-child session trees and cascades cancellation across all descendants
/// when a parent session is cancelled or parked.
/// </summary>
public interface IRunTreeCoordinator
{
    /// <summary>
    /// Registers a session in the tree with an optional parent and external cancellation token,
    /// returning the session-scoped linked cancellation token.
    /// </summary>
    /// <param name="sessionId">The session identifier to register.</param>
    /// <param name="parentSessionId">The optional parent session identifier.</param>
    /// <param name="externalCancellation">An optional external cancellation token linked into this session.</param>
    /// <returns>The linked cancellation token for <paramref name="sessionId"/>.</returns>
    CancellationToken RegisterSession(
        SessionId sessionId,
        SessionId? parentSessionId = null,
        CancellationToken externalCancellation = default);

    /// <summary>
    /// Gets the linked cancellation token for <paramref name="sessionId"/>, or <see langword="null"/> if not registered.
    /// </summary>
    /// <param name="sessionId">The session identifier.</param>
    /// <returns>The session's cancellation token if registered; otherwise <see langword="null"/>.</returns>
    CancellationToken? GetToken(SessionId sessionId);

    /// <summary>
    /// Gets the direct child session identifiers of <paramref name="parentSessionId"/>.
    /// </summary>
    /// <param name="parentSessionId">The parent session identifier.</param>
    /// <returns>The direct child session identifiers.</returns>
    IReadOnlyList<SessionId> GetChildren(SessionId parentSessionId);

    /// <summary>
    /// Gets all descendant session identifiers of <paramref name="parentSessionId"/> in breadth-first order.
    /// </summary>
    /// <param name="parentSessionId">The root session identifier.</param>
    /// <returns>All descendant session identifiers.</returns>
    IReadOnlyList<SessionId> GetDescendants(SessionId parentSessionId);

    /// <summary>
    /// Cancels <paramref name="sessionId"/> and cascades cancellation to all of its descendants.
    /// </summary>
    /// <param name="sessionId">The session identifier at the root of the subtree.</param>
    /// <param name="reason">Optional reason explaining why the subtree was cancelled or parked.</param>
    /// <returns>The number of sessions cancelled during this call.</returns>
    int CancelSubtree(SessionId sessionId, string? reason = null);

    /// <summary>
    /// Unregisters a session and disposes its cancellation token source.
    /// </summary>
    /// <param name="sessionId">The session identifier to remove.</param>
    /// <returns><see langword="true"/> if the session was registered and removed; otherwise <see langword="false"/>.</returns>
    bool UnregisterSession(SessionId sessionId);
}
