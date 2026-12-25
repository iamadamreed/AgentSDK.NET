namespace AgentSdk.Nats.Collaboration;

/// <summary>
/// Durable agent-to-agent message envelope published to the <c>&lt;P&gt;_INBOX</c> JetStream stream.
/// </summary>
/// <param name="MessageId">Unique deterministic message identifier used as <c>Nats-Msg-Id</c>.</param>
/// <param name="FromSessionId">Unforgeable sending session identifier.</param>
/// <param name="ToSessionId">Recipient session identifier.</param>
/// <param name="Content">Message body text.</param>
/// <param name="Urgent">Whether the message was routed on the urgent (<c>p0</c>) lane.</param>
/// <param name="HopCount">Observed hop count for loop governance.</param>
/// <param name="HopRemaining">Remaining hop budget after sending this message.</param>
/// <param name="SentAtUtc">UTC timestamp when the message was published.</param>
/// <param name="RunId">Optional owning root run identifier.</param>
public sealed record NatsInboxMessage(
    string MessageId,
    string FromSessionId,
    string ToSessionId,
    string Content,
    bool Urgent,
    int HopCount,
    int HopRemaining,
    DateTimeOffset SentAtUtc,
    string? RunId = null);
