using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Mcp;

/// <summary>
/// Handles governed cross-model messaging tools (<c>send_message</c>, <c>read_inbox</c>).
/// </summary>
public interface ICollaborationBusHandler
{
    /// <summary>
    /// Routes a governed message from <paramref name="fromSession"/> to <paramref name="recipient"/>.
    /// </summary>
    /// <param name="fromSession">Unforgeable sending session identifier.</param>
    /// <param name="recipient">Target session or agent address.</param>
    /// <param name="content">Message body content.</param>
    /// <param name="urgent">Whether the message should be treated as urgent.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The delivery result.</returns>
    Task<CollaborationMessageResult> SendMessageAsync(
        SessionId fromSession,
        string recipient,
        string content,
        bool urgent,
        CancellationToken ct = default);

    /// <summary>
    /// Drains unread governed messages delivered to <paramref name="sessionId"/>.
    /// </summary>
    /// <param name="sessionId">Recipient session identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Unread inbox messages in delivery order.</returns>
    Task<IReadOnlyList<InboxMessageItem>> ReadInboxAsync(
        SessionId sessionId,
        CancellationToken ct = default);

    /// <summary>
    /// Publishes a latest-value status snapshot for <paramref name="sessionId"/>.
    /// </summary>
    /// <param name="sessionId">Publishing session identifier.</param>
    /// <param name="status">Short status token (for example <c>"running"</c>, <c>"blocked"</c>, <c>"done"</c>).</param>
    /// <param name="summary">Human-readable status summary.</param>
    /// <param name="progressPct">Optional 0..100 completion percentage.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The status publication acknowledgement.</returns>
    Task<BroadcastStatusResult> BroadcastStatusAsync(
        SessionId sessionId,
        string status,
        string summary,
        int? progressPct = null,
        CancellationToken ct = default) =>
        Task.FromResult(new BroadcastStatusResult(status, DateTimeOffset.UtcNow));
}
