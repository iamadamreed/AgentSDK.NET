namespace AgentSdk.Mcp;

/// <summary>
/// Represents an unread governed message drained from a session inbox.
/// </summary>
/// <param name="Id">Unique message identifier.</param>
/// <param name="From">Unforgeable sender identity stamped by the host or governor.</param>
/// <param name="SentAtUtc">UTC timestamp when the message was sent.</param>
/// <param name="HopCount">Observed message hop count.</param>
/// <param name="Content">Message body text.</param>
public sealed record InboxMessageItem(
    string Id,
    string From,
    DateTimeOffset SentAtUtc,
    int HopCount,
    string Content);
