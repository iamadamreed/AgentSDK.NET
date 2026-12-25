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
    private static readonly HashSet<string> KnownDiscriminators = new(StringComparer.Ordinal)
    {
        "state",
        "turn",
        "item",
        "delta",
        "interaction_requested",
        "interaction_resolved",
        "send_admitted",
        "usage",
        "quota",
        "agent_proc",
        "notice",
        "flow",
        "unknown",
    };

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
        string? discriminator = TryReadTopLevelDiscriminator(payload);
        if (discriminator is null || KnownDiscriminators.Contains(discriminator))
        {
            return target.Deserialize<AgentEvent>(payload);
        }

        string rawJson = Encoding.UTF8.GetString(payload);
        AgentSdkDiagnostics.UnknownEvents.Add(
            1,
            new KeyValuePair<string, object?>("wire.format", "json"),
            new KeyValuePair<string, object?>("wire.discriminator", discriminator));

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
            RawDiscriminator = discriminator,
            RawPayloadJson = rawJson,
        };
    }

    private static string? TryReadTopLevelDiscriminator(ReadOnlySpan<byte> payload)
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
                return reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }

            reader.Skip();
        }

        return null;
    }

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
