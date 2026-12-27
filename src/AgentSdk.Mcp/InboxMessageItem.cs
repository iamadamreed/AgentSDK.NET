using System.Text.Json.Serialization;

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
    [property: JsonPropertyOrder(3)] string Id,
    [property: JsonPropertyOrder(1)] string From,
    [property: JsonPropertyOrder(4)] DateTimeOffset SentAtUtc,
    [property: JsonPropertyOrder(2)] int HopCount,
    [property: JsonPropertyOrder(0)] string Content);
