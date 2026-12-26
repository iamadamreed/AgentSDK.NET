using System.Globalization;
using System.Text;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Serialization.Protobuf.Generated.Session.V1;
using Google.Protobuf;
using Google.Protobuf.Collections;

namespace AgentSdk.Serialization.Protobuf.Mappers;

internal static class ProtoPrimitives
{
    private const int MaxVarintBytes = 10;

    internal static int? FindFirstUnknownFieldNumber(ReadOnlySpan<byte> payload, int maxKnownFieldNumber)
    {
        int offset = 0;
        while (offset < payload.Length)
        {
            if (!TryReadVarint(payload, ref offset, out ulong tag) || tag == 0)
            {
                return null;
            }

            int fieldNumber = (int)(tag >> 3);
            if (fieldNumber == 0)
            {
                return null;
            }

            if (fieldNumber > maxKnownFieldNumber)
            {
                return fieldNumber;
            }

            int wireType = (int)(tag & 0x7);
            if (!TrySkipField(payload, ref offset, wireType))
            {
                return null;
            }
        }

        return null;
    }

    internal static bool TryReadVarint(ReadOnlySpan<byte> data, ref int offset, out ulong value)
    {
        value = 0;
        int shift = 0;

        for (int i = 0; i < MaxVarintBytes && offset < data.Length; i++)
        {
            byte b = data[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return true;
            }

            shift += 7;
        }

        return false;
    }

    internal static bool TrySkipField(ReadOnlySpan<byte> data, ref int offset, int wireType)
    {
        switch (wireType)
        {
            case 0: // Varint
                return TryReadVarint(data, ref offset, out _);

            case 1: // 64-bit
                if (data.Length - offset < 8)
                {
                    return false;
                }

                offset += 8;
                return true;

            case 2: // Length-delimited
                if (!TryReadVarint(data, ref offset, out ulong length) || length > (ulong)(data.Length - offset))
                {
                    return false;
                }

                offset += (int)length;
                return true;

            case 3: // Start group
                return TrySkipGroup(data, ref offset);

            case 4: // End group
                return false;

            case 5: // 32-bit
                if (data.Length - offset < 4)
                {
                    return false;
                }

                offset += 4;
                return true;

            default:
                return false;
        }
    }

    private static bool TrySkipGroup(ReadOnlySpan<byte> data, ref int offset)
    {
        while (offset < data.Length)
        {
            if (!TryReadVarint(data, ref offset, out ulong tag) || tag == 0)
            {
                return false;
            }

            int wireType = (int)(tag & 0x7);
            if (wireType == 4)
            {
                return true;
            }

            if (!TrySkipField(data, ref offset, wireType))
            {
                return false;
            }
        }

        return false;
    }

    internal static void RecordUnknownEvent(string discriminator) =>
        AgentSdkDiagnostics.UnknownEvents.Add(
            1,
            new KeyValuePair<string, object?>("wire.format", "protobuf"),
            new KeyValuePair<string, object?>("wire.discriminator", discriminator));

    internal static ProcessIdentityProto ToProcessIdentityProto(ProcessIdentity value)
    {
        ProcessIdentityProto proto = new()
        {
            ProcessId = value.ProcessId,
            StartTimeUtcTicks = value.StartTimeUtcTicks,
        };

        if (value.HolderProcessId is { } holderPid)
        {
            proto.HolderProcessId = holderPid;
        }

        return proto;
    }

    internal static ProcessIdentity FromProcessIdentityProto(ProcessIdentityProto proto) =>
        new(
            proto.ProcessId,
            proto.StartTimeUtcTicks,
            proto.HasHolderProcessId ? proto.HolderProcessId : null);

    internal static void AppendInteractionOptions(
        IReadOnlyList<InteractionOption> options,
        RepeatedField<InteractionOptionProto> target)
    {
        for (int i = 0; i < options.Count; i++)
        {
            InteractionOption option = options[i];
            InteractionOptionProto proto = new()
            {
                Id = option.Id,
                Label = option.Label,
            };

            if (option.Description is not null)
            {
                proto.Description = option.Description;
            }

            target.Add(proto);
        }
    }

    internal static InteractionOption[] FromInteractionOptions(RepeatedField<InteractionOptionProto> options)
    {
        if (options.Count == 0)
        {
            return [];
        }

        InteractionOption[] result = new InteractionOption[options.Count];
        for (int i = 0; i < options.Count; i++)
        {
            InteractionOptionProto option = options[i];
            result[i] = new InteractionOption(
                option.Id,
                option.Label,
                option.HasDescription ? option.Description : null);
        }

        return result;
    }

    internal static TimestampOffsetProto ToTimestamp(DateTimeOffset value) =>
        new()
        {
            UtcTicks = value.UtcTicks,
            OffsetMinutes = (int)value.Offset.TotalMinutes,
        };

    internal static DateTimeOffset FromTimestamp(TimestampOffsetProto? proto) =>
        proto is null
            ? default
            : FromTimestampTicks(proto.UtcTicks, proto.OffsetMinutes);

    internal static DateTimeOffset FromTimestampTicks(long utcTicks, int offsetMinutes) =>
        new DateTimeOffset(utcTicks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(offsetMinutes));

    internal static DateTimeOffset? FromOptionalTimestamp(TimestampOffsetProto? proto) =>
        proto is null ? null : FromTimestamp(proto);

    internal static string FormatDecimal(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    internal static decimal ParseRequiredDecimal(string raw, string fieldName)
    {
        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed))
        {
            return parsed;
        }

        throw new InvalidDataException($"Invalid decimal value '{raw}' for field '{fieldName}'.");
    }

    internal static decimal ParseRequiredDecimalOrDefault(string raw, string fieldName) =>
        string.IsNullOrEmpty(raw) ? 0m : ParseRequiredDecimal(raw, fieldName);

    // Wire enum values 0..6 match AgentSdk.Abstractions.Events.SessionState identically.
    internal static SessionStateProto ToSessionStateProto(SessionState value) =>
        (uint)value <= (uint)SessionState.Closed
            ? (SessionStateProto)value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported SessionState value.");

    internal static SessionState FromSessionStateProto(SessionStateProto value)
    {
        if ((uint)value <= (uint)SessionStateProto.Closed)
        {
            return (SessionState)value;
        }

        RecordUnknownEvent($"enum:SessionStateProto:{(int)value}");
        return SessionState.Unspecified;
    }

    // Wire enum values 0..8 match AgentSdk.Abstractions.Events.TurnOutcome identically.
    internal static TurnOutcomeProto ToTurnOutcomeProto(TurnOutcome value) =>
        (uint)value <= (uint)TurnOutcome.ProcessExit
            ? (TurnOutcomeProto)value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported TurnOutcome value.");

    internal static TurnOutcome FromTurnOutcomeProto(TurnOutcomeProto value)
    {
        if ((uint)value <= (uint)TurnOutcomeProto.ProcessExit)
        {
            return (TurnOutcome)value;
        }

        RecordUnknownEvent($"enum:TurnOutcomeProto:{(int)value}");
        return TurnOutcome.Unspecified;
    }

    // Wire enum values 0..10 match AgentSdk.Abstractions.Hosting.ProcessExitReason identically.
    internal static ProcessExitReasonProto ToProcessExitReasonProto(ProcessExitReason value) =>
        (uint)value <= (uint)ProcessExitReason.OutputLimitExceeded
            ? (ProcessExitReasonProto)value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported ProcessExitReason value.");

    internal static ProcessExitReason FromProcessExitReasonProto(ProcessExitReasonProto value)
    {
        if ((uint)value <= (uint)ProcessExitReasonProto.OutputLimitExceeded)
        {
            return (ProcessExitReason)value;
        }

        RecordUnknownEvent($"enum:ProcessExitReasonProto:{(int)value}");
        return ProcessExitReason.Normal;
    }

    internal static int ComputeTimestampSize(long utcTicks, int offsetMinutes)
    {
        int size = 0;
        if (utcTicks != 0)
        {
            size += 1 + Google.Protobuf.CodedOutputStream.ComputeInt64Size(utcTicks);
        }

        if (offsetMinutes != 0)
        {
            size += 1 + Google.Protobuf.CodedOutputStream.ComputeInt32Size(offsetMinutes);
        }

        return size;
    }

    internal static bool TryReadLengthDelimited(ReadOnlySpan<byte> data, ref int offset, out ReadOnlySpan<byte> slice)
    {
        if (!TryReadVarint(data, ref offset, out ulong length) || length > (ulong)(data.Length - offset))
        {
            slice = default;
            return false;
        }

        int len = (int)length;
        slice = data.Slice(offset, len);
        offset += len;
        return true;
    }

    internal static bool TryReadString(ReadOnlySpan<byte> data, ref int offset, out string value)
    {
        if (!TryReadLengthDelimited(data, ref offset, out ReadOnlySpan<byte> slice))
        {
            value = string.Empty;
            return false;
        }

        value = slice.IsEmpty ? string.Empty : Encoding.UTF8.GetString(slice);
        return true;
    }

    internal static void WriteContentDeltaFast(Span<byte> destination, ContentDeltaEvent value)
    {
        int offset = WriteContentDeltaHeader(destination, value);
        WriteContentDeltaBody(destination, ref offset, value);
    }

    private static int WriteContentDeltaHeader(Span<byte> destination, ContentDeltaEvent value)
    {
        int offset = 0;
        WriteStringField(destination, ref offset, 0x0A, value.SessionId.Value);
        WriteUInt64Field(destination, ref offset, 0x10, value.Sequence);
        WriteStringField(destination, ref offset, 0x1A, value.JournalEpoch);
        WriteUInt64Field(destination, ref offset, 0x20, value.WorkerEpoch);
        WriteUInt64Field(destination, ref offset, 0x28, value.AgentEpoch);
        WriteUInt64Field(destination, ref offset, 0x30, value.SourceLine);
        WriteTimestampSpanField(destination, ref offset, 0x3A, value.SourceTimestampUtc.UtcTicks, (int)value.SourceTimestampUtc.Offset.TotalMinutes);
        WriteTimestampSpanField(destination, ref offset, 0x42, value.PublishedAtUtc.UtcTicks, (int)value.PublishedAtUtc.Offset.TotalMinutes);
        WriteStringField(destination, ref offset, 0x4A, value.EventId);
        return offset;
    }

    private static void WriteContentDeltaBody(Span<byte> destination, ref int offset, ContentDeltaEvent value)
    {
        int payloadSize = ComputeContentDeltaPayloadSize(value);
        destination[offset++] = 0x6A; // field 13
        WriteVarint(destination, ref offset, (ulong)payloadSize);
        WriteStringField(destination, ref offset, 0x0A, value.ItemId);
        WriteUInt64Field(destination, ref offset, 0x10, value.ByteOffset);
        WriteStringField(destination, ref offset, 0x1A, value.DeltaText);
    }

    private static void WriteStringField(Span<byte> destination, ref int offset, byte tag, string value)
    {
        if (value.Length == 0)
        {
            return;
        }

        destination[offset++] = tag;
        int byteCount = Encoding.UTF8.GetByteCount(value);
        WriteVarint(destination, ref offset, (ulong)byteCount);
        Encoding.UTF8.GetBytes(value, destination.Slice(offset, byteCount));
        offset += byteCount;
    }

    private static void WriteUInt64Field(Span<byte> destination, ref int offset, byte tag, ulong value)
    {
        if (value == 0)
        {
            return;
        }

        destination[offset++] = tag;
        WriteVarint(destination, ref offset, value);
    }

    private static void WriteTimestampSpanField(
        Span<byte> destination,
        ref int offset,
        byte tag,
        long utcTicks,
        int offsetMinutes)
    {
        int size = ComputeTimestampSize(utcTicks, offsetMinutes);
        destination[offset++] = tag;
        WriteVarint(destination, ref offset, (ulong)size);
        if (utcTicks != 0)
        {
            destination[offset++] = 0x08;
            WriteVarint(destination, ref offset, unchecked((ulong)utcTicks));
        }

        if (offsetMinutes != 0)
        {
            destination[offset++] = 0x10;
            WriteVarint(destination, ref offset, unchecked((ulong)offsetMinutes));
        }
    }

    private static void WriteVarint(Span<byte> destination, ref int offset, ulong value)
    {
        while (value >= 0x80)
        {
            destination[offset++] = (byte)((value & 0x7F) | 0x80);
            value >>= 7;
        }

        destination[offset++] = (byte)value;
    }

    internal static int ComputeContentDeltaPayloadSize(ContentDeltaEvent delta)
    {
        int size = 0;
        if (delta.ItemId.Length != 0)
        {
            size += 1 + CodedOutputStream.ComputeStringSize(delta.ItemId);
        }

        if (delta.ByteOffset != 0)
        {
            size += 1 + CodedOutputStream.ComputeUInt64Size(delta.ByteOffset);
        }

        if (delta.DeltaText.Length != 0)
        {
            size += 1 + CodedOutputStream.ComputeStringSize(delta.DeltaText);
        }

        return size;
    }

    internal static int ComputeContentDeltaEnvelopeSize(ContentDeltaEvent value)
    {
        int size = 0;
        if (value.SessionId.Value.Length != 0)
        {
            size += 1 + Google.Protobuf.CodedOutputStream.ComputeStringSize(value.SessionId.Value);
        }

        if (value.Sequence != 0)
        {
            size += 1 + Google.Protobuf.CodedOutputStream.ComputeUInt64Size(value.Sequence);
        }

        if (value.JournalEpoch.Length != 0)
        {
            size += 1 + Google.Protobuf.CodedOutputStream.ComputeStringSize(value.JournalEpoch);
        }

        if (value.WorkerEpoch != 0)
        {
            size += 1 + Google.Protobuf.CodedOutputStream.ComputeUInt64Size(value.WorkerEpoch);
        }

        if (value.AgentEpoch != 0)
        {
            size += 1 + Google.Protobuf.CodedOutputStream.ComputeUInt64Size(value.AgentEpoch);
        }

        if (value.SourceLine != 0)
        {
            size += 1 + Google.Protobuf.CodedOutputStream.ComputeUInt64Size(value.SourceLine);
        }

        int srcTsSize = ComputeTimestampSize(value.SourceTimestampUtc.UtcTicks, (int)value.SourceTimestampUtc.Offset.TotalMinutes);
        size += 1 + Google.Protobuf.CodedOutputStream.ComputeLengthSize(srcTsSize) + srcTsSize;

        int pubTsSize = ComputeTimestampSize(value.PublishedAtUtc.UtcTicks, (int)value.PublishedAtUtc.Offset.TotalMinutes);
        size += 1 + Google.Protobuf.CodedOutputStream.ComputeLengthSize(pubTsSize) + pubTsSize;

        if (value.EventId.Length != 0)
        {
            size += 1 + Google.Protobuf.CodedOutputStream.ComputeStringSize(value.EventId);
        }

        int payloadSize = ComputeContentDeltaPayloadSize(value);
        size += 1 + Google.Protobuf.CodedOutputStream.ComputeLengthSize(payloadSize) + payloadSize;
        return size;
    }
}
