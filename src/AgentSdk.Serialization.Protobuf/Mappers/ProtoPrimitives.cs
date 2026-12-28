using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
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

    // Wire enum values 0..9 match AgentSdk.Abstractions.Events.TurnOutcome identically.
    internal static TurnOutcomeProto ToTurnOutcomeProto(TurnOutcome value) =>
        (uint)value <= (uint)TurnOutcome.Refusal
            ? (TurnOutcomeProto)value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported TurnOutcome value.");

    internal static TurnOutcome FromTurnOutcomeProto(TurnOutcomeProto value)
    {
        if ((uint)value <= (uint)TurnOutcomeProto.Refusal)
        {
            return (TurnOutcome)value;
        }

        RecordUnknownEvent($"enum:TurnOutcomeProto:{(int)value}");
        return TurnOutcome.Unspecified;
    }

    // Wire enum values 0..2 match AgentSdk.Abstractions.Events.ContentDeltaKind identically.
    internal static ContentDeltaKindProto ToContentDeltaKindProto(ContentDeltaKind value) =>
        (uint)value <= (uint)ContentDeltaKind.ToolInputJson
            ? (ContentDeltaKindProto)value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported ContentDeltaKind value.");

    internal static ContentDeltaKind FromContentDeltaKindProto(ContentDeltaKindProto value)
    {
        if ((uint)value <= (uint)ContentDeltaKindProto.ToolInputJson)
        {
            return (ContentDeltaKind)value;
        }

        RecordUnknownEvent($"enum:ContentDeltaKindProto:{(int)value}");
        return ContentDeltaKind.Text;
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
            size += 1 + CodedOutputStream.ComputeInt64Size(utcTicks);
        }

        if (offsetMinutes != 0)
        {
            size += 1 + CodedOutputStream.ComputeInt32Size(offsetMinutes);
        }

        return size;
    }

    internal static bool TryReadLengthDelimited(ReadOnlySpan<byte> data, scoped ref int offset, out ReadOnlySpan<byte> slice)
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

    internal static bool TryReadBool(ReadOnlySpan<byte> data, ref int offset, out bool value)
    {
        if (!TryReadVarint(data, ref offset, out ulong raw))
        {
            value = false;
            return false;
        }

        value = raw != 0;
        return true;
    }

    internal static bool TryReadInt32(ReadOnlySpan<byte> data, ref int offset, out int value)
    {
        if (!TryReadVarint(data, ref offset, out ulong raw))
        {
            value = 0;
            return false;
        }

        value = unchecked((int)raw);
        return true;
    }

    internal static bool TryReadInt64(ReadOnlySpan<byte> data, ref int offset, out long value)
    {
        if (!TryReadVarint(data, ref offset, out ulong raw))
        {
            value = 0;
            return false;
        }

        value = unchecked((long)raw);
        return true;
    }

    internal static bool TryReadDouble(ReadOnlySpan<byte> data, ref int offset, out double value)
    {
        if (data.Length - offset < 8)
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(offset, 8));
        offset += 8;
        return true;
    }

    internal static bool TryReadTimestampField(
        ReadOnlySpan<byte> payload,
        ref int offset,
        ref long utcTicks,
        ref int offsetMinutes)
    {
        if (!TryReadLengthDelimited(payload, ref offset, out ReadOnlySpan<byte> sub))
        {
            return false;
        }

        int subOffset = 0;
        while (subOffset < sub.Length)
        {
            if (!TryReadVarint(sub, ref subOffset, out ulong tag) || tag == 0)
            {
                return false;
            }

            switch (tag)
            {
                case 0x08:
                    if (!TryReadVarint(sub, ref subOffset, out ulong rawTicks))
                    {
                        return false;
                    }

                    utcTicks = unchecked((long)rawTicks);
                    break;
                case 0x10:
                    if (!TryReadVarint(sub, ref subOffset, out ulong rawMinutes))
                    {
                        return false;
                    }

                    offsetMinutes = unchecked((int)rawMinutes);
                    break;
                default:
                    if (!TrySkipField(sub, ref subOffset, (int)(tag & 0x7)))
                    {
                        return false;
                    }

                    break;
            }
        }

        return true;
    }

    internal static decimal ParseRequiredDecimalUtf8(ReadOnlySpan<byte> raw, string fieldName)
    {
        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed))
        {
            return parsed;
        }

        throw new InvalidDataException($"Invalid decimal value '{Encoding.UTF8.GetString(raw)}' for field '{fieldName}'.");
    }

    internal static string DecodeString(ReadOnlySpan<byte> utf8) =>
        utf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(utf8);

    internal static SessionId DecodeSessionId(ReadOnlySpan<byte> utf8) =>
        new(DecodeString(utf8));

    internal static int GetUtf8ByteCount(string? value) =>
        string.IsNullOrEmpty(value) ? 0 : Encoding.UTF8.GetByteCount(value);

    internal static int ComputeStringFieldSize(int tagSize, int utf8ByteCount) =>
        utf8ByteCount == 0 ? 0 : tagSize + CodedOutputStream.ComputeLengthSize(utf8ByteCount) + utf8ByteCount;

    internal static int ComputeOptionalStringFieldSize(int tagSize, string? value, int utf8ByteCount) =>
        value is null ? 0 : tagSize + CodedOutputStream.ComputeLengthSize(utf8ByteCount) + utf8ByteCount;

    internal static int ComputeVarintFieldSize(int tagSize, ulong value) =>
        value == 0 ? 0 : tagSize + CodedOutputStream.ComputeUInt64Size(value);

    internal static int ComputeOptionalInt32FieldSize(int tagSize, int? value) =>
        value.HasValue ? tagSize + CodedOutputStream.ComputeInt32Size(value.Value) : 0;

    internal static int ComputeOptionalInt64FieldSize(int tagSize, long? value) =>
        value.HasValue ? tagSize + CodedOutputStream.ComputeInt64Size(value.Value) : 0;

    internal static int ComputeRepeatedStringFieldSize(int tagSize, IReadOnlyList<string> values)
    {
        int total = 0;
        for (int i = 0; i < values.Count; i++)
        {
            int bytes = GetUtf8ByteCount(values[i]);
            total += tagSize + CodedOutputStream.ComputeLengthSize(bytes) + bytes;
        }

        return total;
    }

    internal static int ComputeTimestampFieldSize(int tagSize, long utcTicks, int offsetMinutes, out int bodySize)
    {
        bodySize = ComputeTimestampSize(utcTicks, offsetMinutes);
        return tagSize + CodedOutputStream.ComputeLengthSize(bodySize) + bodySize;
    }

    [StructLayout(LayoutKind.Auto)]
    internal readonly struct EventHeaderSizes
    {
        public readonly int SessionIdBytes;
        public readonly int JournalEpochBytes;
        public readonly int EventIdBytes;
        public readonly long SrcUtcTicks;
        public readonly int SrcOffsetMinutes;
        public readonly int SrcTsBodySize;
        public readonly long PubUtcTicks;
        public readonly int PubOffsetMinutes;
        public readonly int PubTsBodySize;
        public readonly int TotalSize;

        public EventHeaderSizes(AgentEvent value)
        {
            SessionIdBytes = GetUtf8ByteCount(value.SessionId.Value);
            JournalEpochBytes = GetUtf8ByteCount(value.JournalEpoch);
            EventIdBytes = GetUtf8ByteCount(value.EventId);
            SrcUtcTicks = value.SourceTimestampUtc.UtcTicks;
            SrcOffsetMinutes = (int)value.SourceTimestampUtc.Offset.TotalMinutes;
            PubUtcTicks = value.PublishedAtUtc.UtcTicks;
            PubOffsetMinutes = (int)value.PublishedAtUtc.Offset.TotalMinutes;

            TotalSize = ComputeStringFieldSize(1, SessionIdBytes)
                + ComputeVarintFieldSize(1, value.Sequence)
                + ComputeStringFieldSize(1, JournalEpochBytes)
                + ComputeVarintFieldSize(1, value.WorkerEpoch)
                + ComputeVarintFieldSize(1, value.AgentEpoch)
                + ComputeVarintFieldSize(1, value.SourceLine)
                + ComputeTimestampFieldSize(1, SrcUtcTicks, SrcOffsetMinutes, out SrcTsBodySize)
                + ComputeTimestampFieldSize(1, PubUtcTicks, PubOffsetMinutes, out PubTsBodySize)
                + ComputeStringFieldSize(1, EventIdBytes);
        }
    }

    [StructLayout(LayoutKind.Auto)]
    internal readonly struct ContentDeltaSizes
    {
        public readonly EventHeaderSizes Header;
        public readonly int ItemIdBytes;
        public readonly int DeltaTextBytes;
        public readonly int ParentToolUseIdBytes;
        public readonly int PayloadSize;
        public readonly int TotalSize;

        public ContentDeltaSizes(ContentDeltaEvent value)
        {
            Header = new EventHeaderSizes(value);
            ItemIdBytes = GetUtf8ByteCount(value.ItemId);
            DeltaTextBytes = GetUtf8ByteCount(value.DeltaText);
            ParentToolUseIdBytes = GetUtf8ByteCount(value.ParentToolUseId);
            PayloadSize = ComputeStringFieldSize(1, ItemIdBytes)
                + ComputeVarintFieldSize(1, value.ByteOffset)
                + ComputeStringFieldSize(1, DeltaTextBytes)
                + ComputeVarintFieldSize(1, (ulong)ToContentDeltaKindProto(value.Kind))
                + ComputeOptionalStringFieldSize(1, value.ParentToolUseId, ParentToolUseIdBytes);
            TotalSize = Header.TotalSize + 1 + CodedOutputStream.ComputeLengthSize(PayloadSize) + PayloadSize;
        }
    }

    [StructLayout(LayoutKind.Auto)]
    internal readonly struct TurnEventSizes
    {
        public readonly EventHeaderSizes Header;
        public readonly int TurnIdBytes;
        public readonly int PromptKeyBytes;
        public readonly int StopReasonBytes;
        public readonly int StructuredOutputJsonBytes;
        public readonly int ResultTextBytes;
        public readonly int RawSubtypeBytes;
        public readonly int TerminalReasonBytes;
        public readonly int ApiErrorTypeBytes;
        public readonly int ApiErrorOriginBytes;
        public readonly int ApiErrorBytes;
        public readonly long QuotaResetUtcTicks;
        public readonly int QuotaResetOffsetMinutes;
        public readonly int QuotaResetTsBodySize;
        public readonly bool HasQuotaReset;
        public readonly int PayloadSize;
        public readonly int TotalSize;

        public TurnEventSizes(TurnEvent value)
        {
            Header = new EventHeaderSizes(value);
            TurnIdBytes = GetUtf8ByteCount(value.TurnId);
            PromptKeyBytes = GetUtf8ByteCount(value.PromptKey);
            StopReasonBytes = GetUtf8ByteCount(value.StopReason);
            StructuredOutputJsonBytes = GetUtf8ByteCount(value.StructuredOutputJson);
            ResultTextBytes = GetUtf8ByteCount(value.ResultText);
            RawSubtypeBytes = GetUtf8ByteCount(value.RawSubtype);
            TerminalReasonBytes = GetUtf8ByteCount(value.TerminalReason);
            ApiErrorTypeBytes = GetUtf8ByteCount(value.ApiErrorType);
            ApiErrorOriginBytes = GetUtf8ByteCount(value.ApiErrorOrigin);
            ApiErrorBytes = GetUtf8ByteCount(value.ApiError);
            HasQuotaReset = value.QuotaResetAtUtc.HasValue;
            if (value.QuotaResetAtUtc is { } reset)
            {
                QuotaResetUtcTicks = reset.UtcTicks;
                QuotaResetOffsetMinutes = (int)reset.Offset.TotalMinutes;
                QuotaResetTsBodySize = ComputeTimestampSize(QuotaResetUtcTicks, QuotaResetOffsetMinutes);
            }
            else
            {
                QuotaResetUtcTicks = 0;
                QuotaResetOffsetMinutes = 0;
                QuotaResetTsBodySize = 0;
            }

            PayloadSize = ComputeTurnPayloadSize(value, in this);
            TotalSize = Header.TotalSize + 1 + CodedOutputStream.ComputeLengthSize(PayloadSize) + PayloadSize;
        }

        private static int ComputeTurnPayloadSize(TurnEvent value, in TurnEventSizes s) =>
            ComputeStringFieldSize(1, s.TurnIdBytes)
            + (value.IsCompleted ? 2 : 0)
            + ComputeOptionalStringFieldSize(1, value.PromptKey, s.PromptKeyBytes)
            + ComputeVarintFieldSize(1, (ulong)ToTurnOutcomeProto(value.Outcome))
            + ComputeOptionalStringFieldSize(1, value.StopReason, s.StopReasonBytes)
            + ComputeVarintFieldSize(1, unchecked((ulong)value.DurationMs))
            + (s.HasQuotaReset ? 1 + CodedOutputStream.ComputeLengthSize(s.QuotaResetTsBodySize) + s.QuotaResetTsBodySize : 0)
            + ComputeOptionalStringFieldSize(1, value.StructuredOutputJson, s.StructuredOutputJsonBytes)
            + ComputeOptionalStringFieldSize(1, value.ResultText, s.ResultTextBytes)
            + ComputeRepeatedStringFieldSize(1, value.Errors)
            + ComputeOptionalInt32FieldSize(1, value.NumTurns)
            + ComputeOptionalInt64FieldSize(1, value.DurationApiMs)
            + ComputeOptionalStringFieldSize(1, value.RawSubtype, s.RawSubtypeBytes)
            + ComputeOptionalStringFieldSize(1, value.TerminalReason, s.TerminalReasonBytes)
            + ComputeOptionalInt32FieldSize(1, value.ApiErrorStatus)
            + ComputeOptionalStringFieldSize(2, value.ApiErrorType, s.ApiErrorTypeBytes)
            + ComputeOptionalStringFieldSize(2, value.ApiErrorOrigin, s.ApiErrorOriginBytes)
            + ComputeOptionalStringFieldSize(2, value.ApiError, s.ApiErrorBytes)
            + ComputeOptionalInt32FieldSize(2, value.SafetyStops);
    }

    internal static void WriteEventHeader(Span<byte> destination, ref int offset, AgentEvent value, in EventHeaderSizes sizes)
    {
        WriteStringFieldSized(destination, ref offset, 0x0A, value.SessionId.Value, sizes.SessionIdBytes);
        WriteUInt64Field(destination, ref offset, 0x10, value.Sequence);
        WriteStringFieldSized(destination, ref offset, 0x1A, value.JournalEpoch, sizes.JournalEpochBytes);
        WriteUInt64Field(destination, ref offset, 0x20, value.WorkerEpoch);
        WriteUInt64Field(destination, ref offset, 0x28, value.AgentEpoch);
        WriteUInt64Field(destination, ref offset, 0x30, value.SourceLine);
        WriteTimestampSpanFieldSized(destination, ref offset, 0x3A, sizes.SrcUtcTicks, sizes.SrcOffsetMinutes, sizes.SrcTsBodySize);
        WriteTimestampSpanFieldSized(destination, ref offset, 0x42, sizes.PubUtcTicks, sizes.PubOffsetMinutes, sizes.PubTsBodySize);
        WriteStringFieldSized(destination, ref offset, 0x4A, value.EventId, sizes.EventIdBytes);
    }

    internal static void WriteContentDeltaFast(Span<byte> destination, ContentDeltaEvent value, in ContentDeltaSizes sizes)
    {
        int offset = 0;
        WriteEventHeader(destination, ref offset, value, in sizes.Header);
        destination[offset++] = 0x6A; // field 13
        WriteVarint(destination, ref offset, (ulong)sizes.PayloadSize);
        WriteStringFieldSized(destination, ref offset, 0x0A, value.ItemId, sizes.ItemIdBytes);
        WriteUInt64Field(destination, ref offset, 0x10, value.ByteOffset);
        WriteStringFieldSized(destination, ref offset, 0x1A, value.DeltaText, sizes.DeltaTextBytes);
        WriteUInt64Field(destination, ref offset, 0x20, (ulong)ToContentDeltaKindProto(value.Kind));
        WriteOptionalStringFieldSized(destination, ref offset, 0x2A, value.ParentToolUseId, sizes.ParentToolUseIdBytes);
    }

    internal static void WriteTurnEventFast(Span<byte> destination, TurnEvent value, in TurnEventSizes sizes)
    {
        int offset = 0;
        WriteEventHeader(destination, ref offset, value, in sizes.Header);
        destination[offset++] = 0x5A; // field 11
        WriteVarint(destination, ref offset, (ulong)sizes.PayloadSize);
        WriteStringFieldSized(destination, ref offset, 0x0A, value.TurnId, sizes.TurnIdBytes);
        WriteBoolField(destination, ref offset, 0x10, value.IsCompleted);
        WriteOptionalStringFieldSized(destination, ref offset, 0x1A, value.PromptKey, sizes.PromptKeyBytes);
        WriteUInt64Field(destination, ref offset, 0x20, (ulong)ToTurnOutcomeProto(value.Outcome));
        WriteOptionalStringFieldSized(destination, ref offset, 0x2A, value.StopReason, sizes.StopReasonBytes);
        WriteUInt64Field(destination, ref offset, 0x30, unchecked((ulong)value.DurationMs));
        if (sizes.HasQuotaReset)
        {
            WriteTimestampSpanFieldSized(destination, ref offset, 0x3A, sizes.QuotaResetUtcTicks, sizes.QuotaResetOffsetMinutes, sizes.QuotaResetTsBodySize);
        }

        WriteOptionalStringFieldSized(destination, ref offset, 0x42, value.StructuredOutputJson, sizes.StructuredOutputJsonBytes);
        WriteTurnExtendedFields(destination, ref offset, value, in sizes);
    }

    private static void WriteTurnExtendedFields(Span<byte> destination, ref int offset, TurnEvent value, in TurnEventSizes sizes)
    {
        WriteOptionalStringFieldSized(destination, ref offset, 0x4A, value.ResultText, sizes.ResultTextBytes);
        for (int i = 0; i < value.Errors.Count; i++)
        {
            string err = value.Errors[i];
            WriteRepeatedStringField(destination, ref offset, 0x52, err, GetUtf8ByteCount(err));
        }

        WriteOptionalInt32Field(destination, ref offset, 0x58, value.NumTurns);
        WriteOptionalInt64Field(destination, ref offset, 0x60, value.DurationApiMs);
        WriteOptionalStringFieldSized(destination, ref offset, 0x6A, value.RawSubtype, sizes.RawSubtypeBytes);
        WriteOptionalStringFieldSized(destination, ref offset, 0x72, value.TerminalReason, sizes.TerminalReasonBytes);
        WriteOptionalInt32Field(destination, ref offset, 0x78, value.ApiErrorStatus);
        WriteOptionalStringFieldSized(destination, ref offset, 0x82, 0x01, value.ApiErrorType, sizes.ApiErrorTypeBytes);
        WriteOptionalStringFieldSized(destination, ref offset, 0x8A, 0x01, value.ApiErrorOrigin, sizes.ApiErrorOriginBytes);
        WriteOptionalStringFieldSized(destination, ref offset, 0x92, 0x01, value.ApiError, sizes.ApiErrorBytes);
        WriteOptionalInt32Field(destination, ref offset, 0x98, 0x01, value.SafetyStops);
    }

    internal static int FormatCostUtf8(decimal cost, Span<byte> buffer)
    {
        if (cost.TryFormat(buffer, out int bytesWritten, default, CultureInfo.InvariantCulture))
        {
            return bytesWritten;
        }

        return Encoding.UTF8.GetBytes(FormatDecimal(cost), buffer);
    }

    internal static int ComputeUsageObservedEnvelopeSize(
        UsageObservedEvent value,
        ReadOnlySpan<byte> costUtf8,
        out EventHeaderSizes headerSizes,
        out int turnIdBytes,
        out int modelBytes,
        out int payloadSize)
    {
        headerSizes = new EventHeaderSizes(value);
        turnIdBytes = GetUtf8ByteCount(value.TurnId);
        modelBytes = GetUtf8ByteCount(value.Model);

        payloadSize = ComputeStringFieldSize(1, turnIdBytes)
            + ComputeStringFieldSize(1, modelBytes)
            + ComputeVarintFieldSize(1, value.InputTokens)
            + ComputeVarintFieldSize(1, value.OutputTokens)
            + ComputeVarintFieldSize(1, value.CacheReadTokens)
            + ComputeVarintFieldSize(1, value.CacheWrite5mTokens)
            + ComputeVarintFieldSize(1, value.CacheWrite1hTokens)
            + ComputeVarintFieldSize(1, value.ContextWindowTokens)
            + (value.EstimatedCostUsd.HasValue
                ? ComputeStringFieldSize(1, costUtf8.Length) + 2
                : 0)
            + (value.IsTurnTotal ? 2 : 0);

        // Field 17 tag is 2 bytes (0x8A, 0x01).
        return headerSizes.TotalSize + 2 + CodedOutputStream.ComputeLengthSize(payloadSize) + payloadSize;
    }

    internal static void WriteUsageObservedFast(
        Span<byte> destination,
        UsageObservedEvent value,
        ReadOnlySpan<byte> costUtf8,
        in EventHeaderSizes headerSizes,
        int turnIdBytes,
        int modelBytes,
        int payloadSize)
    {
        int offset = 0;
        WriteEventHeader(destination, ref offset, value, in headerSizes);
        destination[offset++] = 0x8A; // field 17, wire type 2
        destination[offset++] = 0x01;
        WriteVarint(destination, ref offset, (ulong)payloadSize);
        WriteStringFieldSized(destination, ref offset, 0x0A, value.TurnId, turnIdBytes);
        WriteStringFieldSized(destination, ref offset, 0x12, value.Model, modelBytes);
        WriteUInt64Field(destination, ref offset, 0x18, value.InputTokens);
        WriteUInt64Field(destination, ref offset, 0x20, value.OutputTokens);
        WriteUInt64Field(destination, ref offset, 0x28, value.CacheReadTokens);
        WriteUInt64Field(destination, ref offset, 0x30, value.CacheWrite5mTokens);
        WriteUInt64Field(destination, ref offset, 0x38, value.CacheWrite1hTokens);
        WriteUInt64Field(destination, ref offset, 0x40, value.ContextWindowTokens);
        if (value.EstimatedCostUsd.HasValue)
        {
            WriteUtf8BytesField(destination, ref offset, 0x4A, costUtf8);
            WriteBoolField(destination, ref offset, 0x50, true);
        }

        WriteBoolField(destination, ref offset, 0x58, value.IsTurnTotal);
    }

    internal static void WriteStringFieldSized(Span<byte> destination, ref int offset, byte tag, string value, int utf8ByteCount)
    {
        if (utf8ByteCount == 0)
        {
            return;
        }

        destination[offset++] = tag;
        WriteVarint(destination, ref offset, (ulong)utf8ByteCount);
        Encoding.UTF8.GetBytes(value, destination.Slice(offset, utf8ByteCount));
        offset += utf8ByteCount;
    }

    internal static void WriteOptionalStringFieldSized(Span<byte> destination, ref int offset, byte tag, string? value, int utf8ByteCount)
    {
        if (value is null)
        {
            return;
        }

        destination[offset++] = tag;
        WriteVarint(destination, ref offset, (ulong)utf8ByteCount);
        if (utf8ByteCount > 0)
        {
            Encoding.UTF8.GetBytes(value, destination.Slice(offset, utf8ByteCount));
            offset += utf8ByteCount;
        }
    }

    internal static void WriteOptionalStringFieldSized(Span<byte> destination, ref int offset, byte tag0, byte tag1, string? value, int utf8ByteCount)
    {
        if (value is null)
        {
            return;
        }

        destination[offset++] = tag0;
        destination[offset++] = tag1;
        WriteVarint(destination, ref offset, (ulong)utf8ByteCount);
        if (utf8ByteCount > 0)
        {
            Encoding.UTF8.GetBytes(value, destination.Slice(offset, utf8ByteCount));
            offset += utf8ByteCount;
        }
    }

    internal static void WriteOptionalInt32Field(Span<byte> destination, ref int offset, byte tag, int? value)
    {
        if (!value.HasValue)
        {
            return;
        }

        destination[offset++] = tag;
        WriteVarint(destination, ref offset, unchecked((ulong)(long)value.Value));
    }

    internal static void WriteOptionalInt32Field(Span<byte> destination, ref int offset, byte tag0, byte tag1, int? value)
    {
        if (!value.HasValue)
        {
            return;
        }

        destination[offset++] = tag0;
        destination[offset++] = tag1;
        WriteVarint(destination, ref offset, unchecked((ulong)(long)value.Value));
    }

    internal static void WriteOptionalInt64Field(Span<byte> destination, ref int offset, byte tag, long? value)
    {
        if (!value.HasValue)
        {
            return;
        }

        destination[offset++] = tag;
        WriteVarint(destination, ref offset, unchecked((ulong)value.Value));
    }

    internal static void WriteRepeatedStringField(Span<byte> destination, ref int offset, byte tag, string value, int utf8ByteCount)
    {
        destination[offset++] = tag;
        WriteVarint(destination, ref offset, (ulong)utf8ByteCount);
        if (utf8ByteCount > 0)
        {
            Encoding.UTF8.GetBytes(value, destination.Slice(offset, utf8ByteCount));
            offset += utf8ByteCount;
        }
    }

    internal static void WriteUtf8BytesField(Span<byte> destination, ref int offset, byte tag, ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.IsEmpty)
        {
            return;
        }

        destination[offset++] = tag;
        WriteVarint(destination, ref offset, (ulong)utf8Bytes.Length);
        utf8Bytes.CopyTo(destination.Slice(offset, utf8Bytes.Length));
        offset += utf8Bytes.Length;
    }

    internal static void WriteBoolField(Span<byte> destination, ref int offset, byte tag, bool value)
    {
        if (!value)
        {
            return;
        }

        destination[offset++] = tag;
        destination[offset++] = 1;
    }

    internal static void WriteBoolField(Span<byte> destination, ref int offset, byte tag0, byte tag1, bool value)
    {
        if (!value)
        {
            return;
        }

        destination[offset++] = tag0;
        destination[offset++] = tag1;
        destination[offset++] = 1;
    }

    internal static void WriteUInt64Field(Span<byte> destination, ref int offset, byte tag, ulong value)
    {
        if (value == 0)
        {
            return;
        }

        destination[offset++] = tag;
        WriteVarint(destination, ref offset, value);
    }

    internal static void WriteUInt64Field(Span<byte> destination, ref int offset, byte tag0, byte tag1, ulong value)
    {
        if (value == 0)
        {
            return;
        }

        destination[offset++] = tag0;
        destination[offset++] = tag1;
        WriteVarint(destination, ref offset, value);
    }

    internal static void WriteTimestampSpanFieldSized(
        Span<byte> destination,
        ref int offset,
        byte tag,
        long utcTicks,
        int offsetMinutes,
        int bodySize)
    {
        destination[offset++] = tag;
        WriteVarint(destination, ref offset, (ulong)bodySize);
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

    internal static void WriteTimestampSpanFieldSized(
        Span<byte> destination,
        ref int offset,
        byte tag0,
        byte tag1,
        long utcTicks,
        int offsetMinutes,
        int bodySize)
    {
        destination[offset++] = tag0;
        destination[offset++] = tag1;
        WriteVarint(destination, ref offset, (ulong)bodySize);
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

    internal static void WriteVarint(Span<byte> destination, ref int offset, ulong value)
    {
        while (value >= 0x80)
        {
            destination[offset++] = (byte)((value & 0x7F) | 0x80);
            value >>= 7;
        }

        destination[offset++] = (byte)value;
    }
}
