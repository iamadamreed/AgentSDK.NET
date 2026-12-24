using System.Text.Json.Serialization;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// JetStream advisory payload published to <c>$JS.EVENT.ADVISORY.CONSUMER.MAX_DELIVERIES</c>
/// when a message exhausts its configured delivery limit.
/// </summary>
public sealed record NatsJsMaxDeliverAdvisory
{
    /// <summary>Gets the advisory type identifier.</summary>
    [JsonPropertyName("type")]
    public string? Type { get; init; }

    /// <summary>Gets the stream name containing the poison message.</summary>
    [JsonPropertyName("stream")]
    public string? Stream { get; init; }

    /// <summary>Gets the consumer name whose delivery count was exhausted.</summary>
    [JsonPropertyName("consumer")]
    public string? Consumer { get; init; }

    /// <summary>Gets the stream sequence number of the dead-lettered message.</summary>
    [JsonPropertyName("stream_seq")]
    public ulong StreamSeq { get; init; }

    /// <summary>Gets the total delivery attempts performed before escalation.</summary>
    [JsonPropertyName("deliveries")]
    public int Deliveries { get; init; }

    /// <summary>Gets the UTC timestamp when the advisory was emitted.</summary>
    [JsonPropertyName("timestamp")]
    public DateTimeOffset? Timestamp { get; init; }
}
