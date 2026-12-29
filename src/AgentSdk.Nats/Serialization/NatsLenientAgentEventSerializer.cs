using System.Buffers;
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

    public void Serialize<T>(T value, IBufferWriter<byte> writer) => _inner.Serialize(value, writer);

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

        AgentSdkDiagnostics.UnknownEvents.Add(
            1,
            new KeyValuePair<string, object?>("wire.format", "json"),
            new KeyValuePair<string, object?>("wire.discriminator", unknownDiscriminator));

        return ParseUnknownAgentEventSinglePass(payload, unknownDiscriminator);
    }

    private static UnknownAgentEvent ParseUnknownAgentEventSinglePass(
        ReadOnlySpan<byte> payload,
        string unknownDiscriminator)
    {
        EnvelopeAccumulator acc = default;
        Utf8JsonReader reader = new(payload);
        if (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                EnvelopeField field = ClassifyEnvelopeField(ref reader);
                if (!reader.Read())
                {
                    break;
                }

                ApplyEnvelopeField(ref reader, field, ref acc);
            }
        }

        return new UnknownAgentEvent
        {
            SessionId = new SessionId(acc.SessionId ?? "unknown"),
            Sequence = acc.Sequence,
            JournalEpoch = acc.JournalEpoch ?? "unknown",
            WorkerEpoch = acc.WorkerEpoch,
            AgentEpoch = acc.AgentEpoch,
            SourceLine = acc.SourceLine,
            SourceTimestampUtc = acc.SourceTimestampUtc,
            PublishedAtUtc = acc.PublishedAtUtc,
            EventId = acc.EventId ?? "unknown",
            RawDiscriminator = unknownDiscriminator,
            RawPayloadJson = Encoding.UTF8.GetString(payload),
        };
    }

    private static void ApplyEnvelopeField(
        ref Utf8JsonReader reader,
        EnvelopeField field,
        ref EnvelopeAccumulator acc)
    {
        switch (field)
        {
            case EnvelopeField.SessionId:
                acc.SessionId = ReadNonWhiteSpaceString(ref reader) ?? acc.SessionId;
                break;
            case EnvelopeField.JournalEpoch:
                acc.JournalEpoch = ReadNonWhiteSpaceString(ref reader) ?? acc.JournalEpoch;
                break;
            case EnvelopeField.EventId:
                acc.EventId = ReadNonWhiteSpaceString(ref reader) ?? acc.EventId;
                break;
            case EnvelopeField.Sequence:
                acc.Sequence = ReadUInt64OrSkip(ref reader, acc.Sequence);
                break;
            case EnvelopeField.WorkerEpoch:
                acc.WorkerEpoch = ReadUInt64OrSkip(ref reader, acc.WorkerEpoch);
                break;
            case EnvelopeField.AgentEpoch:
                acc.AgentEpoch = ReadUInt64OrSkip(ref reader, acc.AgentEpoch);
                break;
            case EnvelopeField.SourceLine:
                acc.SourceLine = ReadUInt64OrSkip(ref reader, acc.SourceLine);
                break;
            case EnvelopeField.SourceTimestampUtc:
                acc.SourceTimestampUtc = ReadDateTimeOffsetOrSkip(ref reader, acc.SourceTimestampUtc);
                break;
            case EnvelopeField.PublishedAtUtc:
                acc.PublishedAtUtc = ReadDateTimeOffsetOrSkip(ref reader, acc.PublishedAtUtc);
                break;
            default:
                reader.Skip();
                break;
        }
    }

    private static ulong ReadUInt64OrSkip(ref Utf8JsonReader reader, ulong fallback)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetUInt64(out ulong value))
        {
            return value;
        }

        reader.Skip();
        return fallback;
    }

    private static DateTimeOffset ReadDateTimeOffsetOrSkip(ref Utf8JsonReader reader, DateTimeOffset fallback)
    {
        if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out DateTimeOffset value))
        {
            return value;
        }

        reader.Skip();
        return fallback;
    }

    private struct EnvelopeAccumulator
    {
        public string? SessionId;
        public string? JournalEpoch;
        public string? EventId;
        public ulong Sequence;
        public ulong WorkerEpoch;
        public ulong AgentEpoch;
        public ulong SourceLine;
        public DateTimeOffset SourceTimestampUtc;
        public DateTimeOffset PublishedAtUtc;
    }

    private static string? ReadNonWhiteSpaceString(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return null;
        }

        string? value = reader.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static EnvelopeField ClassifyEnvelopeField(ref Utf8JsonReader reader)
    {
        if (!reader.ValueIsEscaped)
        {
            ReadOnlySpan<byte> name = reader.ValueSpan;
            return name.Length switch
            {
                7 when Ascii.EqualsIgnoreCase(name, "eventId"u8) => EnvelopeField.EventId,
                8 when Ascii.EqualsIgnoreCase(name, "sequence"u8) => EnvelopeField.Sequence,
                9 when Ascii.EqualsIgnoreCase(name, "sessionId"u8) => EnvelopeField.SessionId,
                10 when Ascii.EqualsIgnoreCase(name, "agentEpoch"u8) => EnvelopeField.AgentEpoch,
                10 when Ascii.EqualsIgnoreCase(name, "sourceLine"u8) => EnvelopeField.SourceLine,
                11 when Ascii.EqualsIgnoreCase(name, "workerEpoch"u8) => EnvelopeField.WorkerEpoch,
                12 when Ascii.EqualsIgnoreCase(name, "journalEpoch"u8) => EnvelopeField.JournalEpoch,
                14 when Ascii.EqualsIgnoreCase(name, "publishedAtUtc"u8) => EnvelopeField.PublishedAtUtc,
                18 when Ascii.EqualsIgnoreCase(name, "sourceTimestampUtc"u8) => EnvelopeField.SourceTimestampUtc,
                _ => EnvelopeField.Other,
            };
        }

        string? decoded = reader.GetString();
        if (decoded is null)
        {
            return EnvelopeField.Other;
        }

        return decoded.Length switch
        {
            7 when string.Equals(decoded, "eventId", StringComparison.OrdinalIgnoreCase) => EnvelopeField.EventId,
            8 when string.Equals(decoded, "sequence", StringComparison.OrdinalIgnoreCase) => EnvelopeField.Sequence,
            9 when string.Equals(decoded, "sessionId", StringComparison.OrdinalIgnoreCase) => EnvelopeField.SessionId,
            10 when string.Equals(decoded, "agentEpoch", StringComparison.OrdinalIgnoreCase) => EnvelopeField.AgentEpoch,
            10 when string.Equals(decoded, "sourceLine", StringComparison.OrdinalIgnoreCase) => EnvelopeField.SourceLine,
            11 when string.Equals(decoded, "workerEpoch", StringComparison.OrdinalIgnoreCase) => EnvelopeField.WorkerEpoch,
            12 when string.Equals(decoded, "journalEpoch", StringComparison.OrdinalIgnoreCase) => EnvelopeField.JournalEpoch,
            14 when string.Equals(decoded, "publishedAtUtc", StringComparison.OrdinalIgnoreCase) => EnvelopeField.PublishedAtUtc,
            18 when string.Equals(decoded, "sourceTimestampUtc", StringComparison.OrdinalIgnoreCase) => EnvelopeField.SourceTimestampUtc,
            _ => EnvelopeField.Other,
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

    private static bool IsKnownDiscriminator(ref Utf8JsonReader reader)
    {
        if (!reader.ValueIsEscaped)
        {
            ReadOnlySpan<byte> span = reader.ValueSpan;
            return span.Length switch
            {
                4 => span.SequenceEqual("turn"u8)
                    || span.SequenceEqual("item"u8)
                    || span.SequenceEqual("flow"u8),
                5 => span.SequenceEqual("state"u8)
                    || span.SequenceEqual("delta"u8)
                    || span.SequenceEqual("usage"u8)
                    || span.SequenceEqual("quota"u8),
                6 => span.SequenceEqual("notice"u8),
                7 => span.SequenceEqual("unknown"u8),
                10 => span.SequenceEqual("agent_proc"u8),
                13 => span.SequenceEqual("send_admitted"u8),
                16 => span.SequenceEqual("background_tasks"u8),
                20 => span.SequenceEqual("interaction_resolved"u8),
                21 => span.SequenceEqual("interaction_requested"u8),
                _ => false,
            };
        }

        return reader.ValueTextEquals("state"u8)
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
            || reader.ValueTextEquals("unknown"u8)
            || reader.ValueTextEquals("background_tasks"u8);
    }

    private enum EnvelopeField : byte
    {
        Other = 0,
        SessionId = 1,
        Sequence = 2,
        JournalEpoch = 3,
        WorkerEpoch = 4,
        AgentEpoch = 5,
        SourceLine = 6,
        SourceTimestampUtc = 7,
        PublishedAtUtc = 8,
        EventId = 9,
    }
}
