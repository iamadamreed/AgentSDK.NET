using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// AOT-safe <see cref="IAgentSerializer"/> wrapper that decodes unrecognized polymorphic
/// <see cref="AgentEvent"/> <c>$type</c> discriminators into <see cref="UnknownAgentEvent"/>
/// instead of throwing <see cref="JsonException"/>.
/// </summary>
internal sealed class NatsLenientAgentEventSerializer : IAgentSerializer
{
    private readonly IAgentSerializer _inner;

    public NatsLenientAgentEventSerializer(IAgentSerializer inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner is NatsLenientAgentEventSerializer lenient ? lenient._inner : inner;
    }

    public string ContentType => _inner.ContentType;

    public string SchemaVersion => _inner.SchemaVersion;

    public ReadOnlyMemory<byte> Serialize<T>(T value) => _inner.Serialize(value);

    public T Deserialize<T>(ReadOnlySpan<byte> payload)
    {
        if (typeof(T) == typeof(AgentEvent))
        {
            return (T)(object)DeserializeAgentEventLenient(payload, _inner);
        }

        return _inner.Deserialize<T>(payload);
    }

    internal static AgentEvent DeserializeAgentEventLenient(ReadOnlySpan<byte> payload, IAgentSerializer inner)
    {
        IAgentSerializer target = inner is NatsLenientAgentEventSerializer lenient ? lenient._inner : inner;
        string? unknownDiscriminator = TryReadUnknownTopLevelDiscriminator(payload);
        if (unknownDiscriminator is null)
        {
            return target.Deserialize<AgentEvent>(payload);
        }

        string rawJson = Encoding.UTF8.GetString(payload);
        AgentSdkDiagnostics.UnknownEvents.Add(
            1,
            new KeyValuePair<string, object?>("wire.format", "json"),
            new KeyValuePair<string, object?>("wire.discriminator", unknownDiscriminator));

        using JsonDocument doc = JsonDocument.Parse(rawJson);
        JsonElement root = doc.RootElement;

        return new UnknownAgentEvent
        {
            SessionId = new SessionId(ReadRequiredString(root, "sessionId", "unknown")),
            Sequence = ReadUInt64(root, "sequence"),
            JournalEpoch = ReadRequiredString(root, "journalEpoch", "unknown"),
            WorkerEpoch = ReadUInt64(root, "workerEpoch"),
            AgentEpoch = ReadUInt64(root, "agentEpoch"),
            SourceLine = ReadUInt64(root, "sourceLine"),
            SourceTimestampUtc = ReadDateTimeOffset(root, "sourceTimestampUtc"),
            PublishedAtUtc = ReadDateTimeOffset(root, "publishedAtUtc"),
            EventId = ReadRequiredString(root, "eventId", "unknown"),
            RawDiscriminator = unknownDiscriminator,
            RawPayloadJson = rawJson,
        };
    }

    private static string? TryReadUnknownTopLevelDiscriminator(ReadOnlySpan<byte> payload)
    {
        Utf8JsonReader reader = new(payload);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return null;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            bool isType = reader.ValueTextEquals("$type"u8);
            if (!reader.Read())
            {
                return null;
            }

            if (isType)
            {
                if (reader.TokenType != JsonTokenType.String || IsKnownDiscriminator(ref reader))
                {
                    return null;
                }

                return reader.GetString();
            }

            reader.Skip();
        }

        return null;
    }

    private static bool IsKnownDiscriminator(ref Utf8JsonReader reader) =>
        reader.ValueTextEquals("state"u8)
        || reader.ValueTextEquals("turn"u8)
        || reader.ValueTextEquals("item"u8)
        || reader.ValueTextEquals("delta"u8)
        || reader.ValueTextEquals("interaction_requested"u8)
        || reader.ValueTextEquals("interaction_resolved"u8)
        || reader.ValueTextEquals("send_admitted"u8)
        || reader.ValueTextEquals("usage"u8)
        || reader.ValueTextEquals("quota"u8)
        || reader.ValueTextEquals("agent_proc"u8)
        || reader.ValueTextEquals("notice"u8)
        || reader.ValueTextEquals("flow"u8)
        || reader.ValueTextEquals("unknown"u8);

    private static bool TryGetPropertyIgnoreCase(JsonElement root, string name, out JsonElement value)
    {
        if (root.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (JsonProperty prop in root.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string ReadRequiredString(JsonElement root, string name, string fallback)
    {
        if (TryGetPropertyIgnoreCase(root, name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String)
        {
            string? value = prop.GetString();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return fallback;
    }

    private static ulong ReadUInt64(JsonElement root, string name) =>
        TryGetPropertyIgnoreCase(root, name, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetUInt64(out ulong value)
            ? value
            : 0UL;

    private static DateTimeOffset ReadDateTimeOffset(JsonElement root, string name) =>
        TryGetPropertyIgnoreCase(root, name, out JsonElement prop)
        && prop.ValueKind == JsonValueKind.String
        && prop.TryGetDateTimeOffset(out DateTimeOffset value)
            ? value
            : default;
}
