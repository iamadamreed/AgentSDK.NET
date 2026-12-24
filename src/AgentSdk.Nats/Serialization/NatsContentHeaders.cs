using AgentSdk.Abstractions.Serialization;
using NATS.Client.Core;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// Standard NATS message header constants and builder for AgentSDK.NET wire payloads.
/// </summary>
public static class NatsContentHeaders
{
    /// <summary>MIME content-type header name.</summary>
    public const string ContentType = "Content-Type";

    /// <summary>AgentSDK wire schema version header name.</summary>
    public const string SchemaVersion = "X-AgentSdk-Schema";

    /// <summary>JetStream idempotency deduplication message-id header name.</summary>
    public const string MessageId = "Nats-Msg-Id";

    /// <summary>
    /// Creates a <see cref="NatsHeaders"/> instance populated with serializer metadata and optional message ID.
    /// </summary>
    /// <param name="serializer">The serializer describing content type and schema version.</param>
    /// <param name="msgId">Optional JetStream deduplication identifier.</param>
    /// <returns>Populated NATS headers.</returns>
    public static NatsHeaders Create(IAgentSerializer serializer, string? msgId = null)
    {
        ArgumentNullException.ThrowIfNull(serializer);

        NatsHeaders headers = new()
        {
            [ContentType] = serializer.ContentType,
            [SchemaVersion] = serializer.SchemaVersion,
        };

        if (!string.IsNullOrWhiteSpace(msgId))
        {
            headers[MessageId] = msgId;
        }

        return headers;
    }
}
