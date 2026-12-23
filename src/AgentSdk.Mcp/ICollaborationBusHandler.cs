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
}
