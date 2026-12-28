using System.Buffers;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Serialization.Protobuf.Generated.Session.V1;
using Google.Protobuf;

namespace AgentSdk.Serialization.Protobuf.Mappers;

internal static class SessionEventProtoMapper
{
    public static byte[] SerializeEvent(AgentEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);

        switch (value)
        {
            case ContentDeltaEvent delta:
                {
                    ProtoPrimitives.ContentDeltaSizes sizes = new(delta);
                    byte[] buffer = new byte[sizes.TotalSize];
                    ProtoPrimitives.WriteContentDeltaFast(buffer, delta, in sizes);
                    return buffer;
                }

            case TurnEvent turn:
                {
                    ProtoPrimitives.TurnEventSizes sizes = new(turn);
                    byte[] buffer = new byte[sizes.TotalSize];
                    ProtoPrimitives.WriteTurnEventFast(buffer, turn, in sizes);
                    return buffer;
                }

            case UsageObservedEvent usage:
                {
                    Span<byte> costBuf = stackalloc byte[32];
                    ReadOnlySpan<byte> costUtf8 = usage.EstimatedCostUsd is { } cost
                        ? costBuf[..ProtoPrimitives.FormatCostUtf8(cost, costBuf)]
                        : default;
                    int size = ProtoPrimitives.ComputeUsageObservedEnvelopeSize(
                        usage,
                        costUtf8,
                        out ProtoPrimitives.EventHeaderSizes headerSizes,
                        out int turnIdBytes,
                        out int modelBytes,
                        out int payloadSize);
                    byte[] buffer = new byte[size];
                    ProtoPrimitives.WriteUsageObservedFast(buffer, usage, costUtf8, in headerSizes, turnIdBytes, modelBytes, payloadSize);
                    return buffer;
                }

            default:
                return BuildEnvelope(value).ToByteArray();
        }
    }

    public static void SerializeEvent(AgentEvent value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);

        switch (value)
        {
            case ContentDeltaEvent delta:
                {
                    ProtoPrimitives.ContentDeltaSizes sizes = new(delta);
                    Span<byte> destination = writer.GetSpan(sizes.TotalSize);
                    ProtoPrimitives.WriteContentDeltaFast(destination[..sizes.TotalSize], delta, in sizes);
                    writer.Advance(sizes.TotalSize);
                    return;
                }

            case TurnEvent turn:
                {
                    ProtoPrimitives.TurnEventSizes sizes = new(turn);
                    Span<byte> destination = writer.GetSpan(sizes.TotalSize);
                    ProtoPrimitives.WriteTurnEventFast(destination[..sizes.TotalSize], turn, in sizes);
                    writer.Advance(sizes.TotalSize);
                    return;
                }

            case UsageObservedEvent usage:
                {
                    Span<byte> costBuf = stackalloc byte[32];
                    ReadOnlySpan<byte> costUtf8 = usage.EstimatedCostUsd is { } cost
                        ? costBuf[..ProtoPrimitives.FormatCostUtf8(cost, costBuf)]
                        : default;
                    int size = ProtoPrimitives.ComputeUsageObservedEnvelopeSize(
                        usage,
                        costUtf8,
                        out ProtoPrimitives.EventHeaderSizes headerSizes,
                        out int turnIdBytes,
                        out int modelBytes,
                        out int payloadSize);
                    Span<byte> destination = writer.GetSpan(size);
                    ProtoPrimitives.WriteUsageObservedFast(destination[..size], usage, costUtf8, in headerSizes, turnIdBytes, modelBytes, payloadSize);
                    writer.Advance(size);
                    return;
                }

            default:
                BuildEnvelope(value).WriteTo(writer);
                return;
        }
    }

    private static bool TryDeserializeEventFromSlice(in HeaderSlice slice, ReadOnlySpan<byte> payload, out AgentEvent? result)
    {
        EventHeader header = slice.ToHeader();
        result = slice.PayloadFieldNumber switch
        {
            13 when TryDeserializeContentDeltaSpan(in header, slice.Payload, out ContentDeltaEvent? delta) => delta,
            11 when TryDeserializeTurnSpan(in header, slice.Payload, out TurnEvent? turn) => turn,
            17 when TryDeserializeUsageObservedSpan(in header, slice.Payload, out UsageObservedEvent? usage) => usage,
            12 when TryDeserializeTranscriptItemSpan(in header, slice.Payload, out TranscriptItemEvent? item) => item,
            10 when TryDeserializeStateChangedSpan(in header, slice.Payload, out SessionStateChangedEvent? state) => state,
            20 when TryDeserializeNoticeSpan(in header, slice.Payload, out NoticeEvent? notice) => notice,
            16 when TryDeserializeSendAdmittedSpan(in header, slice.Payload, out SendAdmittedEvent? admitted) => admitted,
            21 when TryDeserializeFlowControlSpan(in header, slice.Payload, out FlowControlEvent? flow) => flow,
            19 when TryDeserializeAgentProcessSpan(in header, slice.Payload, out AgentProcessEvent? process) => process,
            14 => FromInteractionRequested(in header, InteractionRequestedPayloadProto.Parser.ParseFrom(slice.Payload)),
            15 => FromInteractionResolved(in header, InteractionResolvedPayloadProto.Parser.ParseFrom(slice.Payload)),
            18 => FromQuotaObserved(in header, QuotaObservedPayloadProto.Parser.ParseFrom(slice.Payload)),
            22 => FromUnknownEvent(in header, UnknownEventPayloadProto.Parser.ParseFrom(slice.Payload)),
            0 => FromUnrecognizedEnvelope(
                in header,
                slice.FirstUnknownFieldNumber > 0 ? slice.FirstUnknownFieldNumber : null,
                AgentEventEnvelopeProto.PayloadOneofCase.None,
                payload),
            _ => null,
        };
        return result is not null;
    }

    public static AgentEvent DeserializeEvent(ReadOnlySpan<byte> payload)
    {
        if (TryScanEnvelopeHeader(payload, out HeaderSlice slice)
            && TryDeserializeEventFromSlice(in slice, payload, out AgentEvent? fast)
            && fast is not null)
        {
            return fast;
        }

        AgentEventEnvelopeProto envelope = AgentEventEnvelopeProto.Parser.ParseFrom(payload);
        EventHeader fallbackHeader = ReadHeader(envelope);

        return envelope.PayloadCase switch
        {
            AgentEventEnvelopeProto.PayloadOneofCase.ContentDelta => FromContentDelta(in fallbackHeader, envelope.ContentDelta),
            AgentEventEnvelopeProto.PayloadOneofCase.Turn => FromTurn(in fallbackHeader, envelope.Turn),
            AgentEventEnvelopeProto.PayloadOneofCase.TranscriptItem => FromTranscriptItem(in fallbackHeader, envelope.TranscriptItem),
            AgentEventEnvelopeProto.PayloadOneofCase.SessionStateChanged => FromStateChanged(in fallbackHeader, envelope.SessionStateChanged),
            AgentEventEnvelopeProto.PayloadOneofCase.InteractionRequested => FromInteractionRequested(in fallbackHeader, envelope.InteractionRequested),
            AgentEventEnvelopeProto.PayloadOneofCase.InteractionResolved => FromInteractionResolved(in fallbackHeader, envelope.InteractionResolved),
            AgentEventEnvelopeProto.PayloadOneofCase.SendAdmitted => FromSendAdmitted(in fallbackHeader, envelope.SendAdmitted),
            AgentEventEnvelopeProto.PayloadOneofCase.UsageObserved => FromUsageObserved(in fallbackHeader, envelope.UsageObserved),
            AgentEventEnvelopeProto.PayloadOneofCase.QuotaObserved => FromQuotaObserved(in fallbackHeader, envelope.QuotaObserved),
            AgentEventEnvelopeProto.PayloadOneofCase.AgentProcess => FromAgentProcess(in fallbackHeader, envelope.AgentProcess),
            AgentEventEnvelopeProto.PayloadOneofCase.Notice => FromNotice(in fallbackHeader, envelope.Notice),
            AgentEventEnvelopeProto.PayloadOneofCase.FlowControl => FromFlowControl(in fallbackHeader, envelope.FlowControl),
            AgentEventEnvelopeProto.PayloadOneofCase.UnknownEvent => FromUnknownEvent(in fallbackHeader, envelope.UnknownEvent),
            _ => FromUnrecognizedEnvelope(
                in fallbackHeader,
                ProtoPrimitives.FindFirstUnknownFieldNumber(payload, maxKnownFieldNumber: 22),
                envelope.PayloadCase,
                payload),
        };
    }

    private ref struct HeaderSlice
    {
        public ReadOnlySpan<byte> SessionId;
        public ulong Sequence;
        public ReadOnlySpan<byte> JournalEpoch;
        public ulong WorkerEpoch;
        public ulong AgentEpoch;
        public ulong SourceLine;
        public long SrcTicks;
        public int SrcOffset;
        public bool HasSrcTs;
        public long PubTicks;
        public int PubOffset;
        public bool HasPubTs;
        public ReadOnlySpan<byte> EventId;
        public int PayloadFieldNumber;
        public ReadOnlySpan<byte> Payload;
        public int FirstUnknownFieldNumber;

        public readonly EventHeader ToHeader() =>
            new(
                ProtoPrimitives.DecodeSessionId(SessionId),
                Sequence,
                ProtoPrimitives.DecodeString(JournalEpoch),
                WorkerEpoch,
                AgentEpoch,
                SourceLine,
                HasSrcTs ? ProtoPrimitives.FromTimestampTicks(SrcTicks, SrcOffset) : default,
                HasPubTs ? ProtoPrimitives.FromTimestampTicks(PubTicks, PubOffset) : default,
                ProtoPrimitives.DecodeString(EventId));
    }

    private static bool TryScanEnvelopeHeader(ReadOnlySpan<byte> payload, out HeaderSlice slice)
    {
        slice = default;
        int offset = 0;

        while (offset < payload.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(payload, ref offset, out ulong tag) || tag == 0)
            {
                return false;
            }

            if (!TryReadEnvelopeField(payload, ref offset, (int)(tag >> 3), (int)(tag & 0x7), ref slice))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryReadEnvelopeField(
        ReadOnlySpan<byte> payload,
        ref int offset,
        int fieldNumber,
        int wireType,
        ref HeaderSlice slice)
    {
        switch (fieldNumber)
        {
            case 1 when wireType == 2: return ProtoPrimitives.TryReadLengthDelimited(payload, ref offset, out slice.SessionId);
            case 2 when wireType == 0: return ProtoPrimitives.TryReadVarint(payload, ref offset, out slice.Sequence);
            case 3 when wireType == 2: return ProtoPrimitives.TryReadLengthDelimited(payload, ref offset, out slice.JournalEpoch);
            case 4 when wireType == 0: return ProtoPrimitives.TryReadVarint(payload, ref offset, out slice.WorkerEpoch);
            case 5 when wireType == 0: return ProtoPrimitives.TryReadVarint(payload, ref offset, out slice.AgentEpoch);
            case 6 when wireType == 0: return ProtoPrimitives.TryReadVarint(payload, ref offset, out slice.SourceLine);
            case 7 when wireType == 2:
                slice.HasSrcTs = true;
                return ProtoPrimitives.TryReadTimestampField(payload, ref offset, ref slice.SrcTicks, ref slice.SrcOffset);
            case 8 when wireType == 2:
                slice.HasPubTs = true;
                return ProtoPrimitives.TryReadTimestampField(payload, ref offset, ref slice.PubTicks, ref slice.PubOffset);
            case 9 when wireType == 2: return ProtoPrimitives.TryReadLengthDelimited(payload, ref offset, out slice.EventId);
            case >= 10 and <= 22 when wireType == 2:
                slice.PayloadFieldNumber = fieldNumber;
                return ProtoPrimitives.TryReadLengthDelimited(payload, ref offset, out slice.Payload);
            default:
                if (fieldNumber == 0)
                {
                    return false;
                }

                if (fieldNumber > 22 && slice.FirstUnknownFieldNumber == 0)
                {
                    slice.FirstUnknownFieldNumber = fieldNumber;
                }

                return ProtoPrimitives.TrySkipField(payload, ref offset, wireType);
        }
    }

    private static bool TryDeserializeContentDeltaSpan(
        in EventHeader h,
        ReadOnlySpan<byte> sub,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ContentDeltaEvent? result)
    {
        ReadOnlySpan<byte> itemId = default;
        ulong byteOffset = 0;
        ReadOnlySpan<byte> deltaText = default;
        int kindRaw = 0;
        ReadOnlySpan<byte> parentToolUseId = default;
        bool hasParentToolUseId = false;

        int offset = 0;
        while (offset < sub.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(sub, ref offset, out ulong tag) || tag == 0)
            {
                result = null;
                return false;
            }

            switch (tag)
            {
                case 0x0A:
                    if (!ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out itemId)) { result = null; return false; }
                    break;
                case 0x10:
                    if (!ProtoPrimitives.TryReadVarint(sub, ref offset, out byteOffset)) { result = null; return false; }
                    break;
                case 0x1A:
                    if (!ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out deltaText)) { result = null; return false; }
                    break;
                case 0x20:
                    if (!ProtoPrimitives.TryReadInt32(sub, ref offset, out kindRaw)) { result = null; return false; }
                    break;
                case 0x2A:
                    hasParentToolUseId = true;
                    if (!ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out parentToolUseId)) { result = null; return false; }
                    break;
                default:
                    if (!ProtoPrimitives.TrySkipField(sub, ref offset, (int)(tag & 0x7))) { result = null; return false; }
                    break;
            }
        }

        result = new ContentDeltaEvent
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            ItemId = ProtoPrimitives.DecodeString(itemId),
            ByteOffset = byteOffset,
            DeltaText = ProtoPrimitives.DecodeString(deltaText),
            Kind = ProtoPrimitives.FromContentDeltaKindProto((ContentDeltaKindProto)kindRaw),
            ParentToolUseId = hasParentToolUseId ? ProtoPrimitives.DecodeString(parentToolUseId) : null,
        };
        return true;
    }

    private static bool TryDeserializeTurnSpan(
        in EventHeader h,
        ReadOnlySpan<byte> sub,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TurnEvent? result)
    {
        TurnSlice s = default;
        int offset = 0;
        while (offset < sub.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(sub, ref offset, out ulong tag) || tag == 0 || !TryReadTurnField(sub, ref offset, tag, ref s))
            {
                result = null;
                return false;
            }
        }

        result = new TurnEvent
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            TurnId = ProtoPrimitives.DecodeString(s.TurnId),
            IsCompleted = s.IsCompleted,
            PromptKey = s.HasPromptKey ? ProtoPrimitives.DecodeString(s.PromptKey) : null,
            Outcome = ProtoPrimitives.FromTurnOutcomeProto((TurnOutcomeProto)s.OutcomeRaw),
            StopReason = s.HasStopReason ? ProtoPrimitives.DecodeString(s.StopReason) : null,
            DurationMs = s.DurationMs,
            QuotaResetAtUtc = s.HasResetTs ? ProtoPrimitives.FromTimestampTicks(s.ResetTicks, s.ResetOffset) : null,
            StructuredOutputJson = s.HasStructuredJson ? ProtoPrimitives.DecodeString(s.StructuredJson) : null,
            ResultText = s.HasResultText ? ProtoPrimitives.DecodeString(s.ResultText) : null,
            Errors = s.Errors is null ? Array.Empty<string>() : s.Errors,
            NumTurns = s.HasNumTurns ? s.NumTurns : null,
            DurationApiMs = s.HasDurationApiMs ? s.DurationApiMs : null,
            RawSubtype = s.HasRawSubtype ? ProtoPrimitives.DecodeString(s.RawSubtype) : null,
            TerminalReason = s.HasTerminalReason ? ProtoPrimitives.DecodeString(s.TerminalReason) : null,
            ApiErrorStatus = s.HasApiErrorStatus ? s.ApiErrorStatus : null,
            ApiErrorType = s.HasApiErrorType ? ProtoPrimitives.DecodeString(s.ApiErrorType) : null,
            ApiErrorOrigin = s.HasApiErrorOrigin ? ProtoPrimitives.DecodeString(s.ApiErrorOrigin) : null,
            ApiError = s.HasApiError ? ProtoPrimitives.DecodeString(s.ApiError) : null,
            SafetyStops = s.HasSafetyStops ? s.SafetyStops : null,
        };
        return true;
    }

    private ref struct TurnSlice
    {
        public ReadOnlySpan<byte> TurnId;
        public bool IsCompleted;
        public ReadOnlySpan<byte> PromptKey;
        public bool HasPromptKey;
        public int OutcomeRaw;
        public ReadOnlySpan<byte> StopReason;
        public bool HasStopReason;
        public long DurationMs;
        public long ResetTicks;
        public int ResetOffset;
        public bool HasResetTs;
        public ReadOnlySpan<byte> StructuredJson;
        public bool HasStructuredJson;
        public ReadOnlySpan<byte> ResultText;
        public bool HasResultText;
        public List<string>? Errors;
        public int NumTurns;
        public bool HasNumTurns;
        public long DurationApiMs;
        public bool HasDurationApiMs;
        public ReadOnlySpan<byte> RawSubtype;
        public bool HasRawSubtype;
        public ReadOnlySpan<byte> TerminalReason;
        public bool HasTerminalReason;
        public int ApiErrorStatus;
        public bool HasApiErrorStatus;
        public ReadOnlySpan<byte> ApiErrorType;
        public bool HasApiErrorType;
        public ReadOnlySpan<byte> ApiErrorOrigin;
        public bool HasApiErrorOrigin;
        public ReadOnlySpan<byte> ApiError;
        public bool HasApiError;
        public int SafetyStops;
        public bool HasSafetyStops;
    }

    private static bool TryReadTurnField(ReadOnlySpan<byte> sub, ref int offset, ulong tag, ref TurnSlice s)
    {
        switch (tag)
        {
            case 0x0A: return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.TurnId);
            case 0x10: return ProtoPrimitives.TryReadBool(sub, ref offset, out s.IsCompleted);
            case 0x1A: s.HasPromptKey = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.PromptKey);
            case 0x20: return ProtoPrimitives.TryReadInt32(sub, ref offset, out s.OutcomeRaw);
            case 0x2A: s.HasStopReason = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.StopReason);
            case 0x30: return ProtoPrimitives.TryReadInt64(sub, ref offset, out s.DurationMs);
            case 0x3A: s.HasResetTs = true; return ProtoPrimitives.TryReadTimestampField(sub, ref offset, ref s.ResetTicks, ref s.ResetOffset);
            case 0x42: s.HasStructuredJson = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.StructuredJson);
            case 0x4A: s.HasResultText = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.ResultText);
            case 0x52:
                if (!ProtoPrimitives.TryReadString(sub, ref offset, out string err)) return false;
                (s.Errors ??= []).Add(err);
                return true;
            case 0x58: s.HasNumTurns = true; return ProtoPrimitives.TryReadInt32(sub, ref offset, out s.NumTurns);
            case 0x60: s.HasDurationApiMs = true; return ProtoPrimitives.TryReadInt64(sub, ref offset, out s.DurationApiMs);
            case 0x6A: s.HasRawSubtype = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.RawSubtype);
            case 0x72: s.HasTerminalReason = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.TerminalReason);
            case 0x78: s.HasApiErrorStatus = true; return ProtoPrimitives.TryReadInt32(sub, ref offset, out s.ApiErrorStatus);
            case 0x82: s.HasApiErrorType = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.ApiErrorType);
            case 0x8A: s.HasApiErrorOrigin = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.ApiErrorOrigin);
            case 0x92: s.HasApiError = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.ApiError);
            case 0x98: s.HasSafetyStops = true; return ProtoPrimitives.TryReadInt32(sub, ref offset, out s.SafetyStops);
            default: return ProtoPrimitives.TrySkipField(sub, ref offset, (int)(tag & 0x7));
        }
    }

    private static bool TryDeserializeUsageObservedSpan(
        in EventHeader h,
        ReadOnlySpan<byte> sub,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out UsageObservedEvent? result)
    {
        UsageSlice s = default;
        int offset = 0;
        while (offset < sub.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(sub, ref offset, out ulong tag) || tag == 0 || !TryReadUsageField(sub, ref offset, tag, ref s))
            {
                result = null;
                return false;
            }
        }

        result = new UsageObservedEvent
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            TurnId = ProtoPrimitives.DecodeString(s.TurnId),
            Model = ProtoPrimitives.DecodeString(s.Model),
            InputTokens = s.InputTokens,
            OutputTokens = s.OutputTokens,
            CacheReadTokens = s.CacheReadTokens,
            CacheWrite5mTokens = s.CacheWrite5mTokens,
            CacheWrite1hTokens = s.CacheWrite1hTokens,
            ContextWindowTokens = s.ContextWindowTokens,
            EstimatedCostUsd = s.HasCost ? ProtoPrimitives.ParseRequiredDecimalUtf8(s.CostUtf8, nameof(UsageObservedEvent.EstimatedCostUsd)) : null,
            IsTurnTotal = s.IsTurnTotal,
        };
        return true;
    }

    private ref struct UsageSlice
    {
        public ReadOnlySpan<byte> TurnId;
        public ReadOnlySpan<byte> Model;
        public ulong InputTokens;
        public ulong OutputTokens;
        public ulong CacheReadTokens;
        public ulong CacheWrite5mTokens;
        public ulong CacheWrite1hTokens;
        public ulong ContextWindowTokens;
        public ReadOnlySpan<byte> CostUtf8;
        public bool HasCost;
        public bool IsTurnTotal;
    }

    private static bool TryReadUsageField(ReadOnlySpan<byte> sub, ref int offset, ulong tag, ref UsageSlice s)
    {
        switch (tag)
        {
            case 0x0A: return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.TurnId);
            case 0x12: return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.Model);
            case 0x18: return ProtoPrimitives.TryReadVarint(sub, ref offset, out s.InputTokens);
            case 0x20: return ProtoPrimitives.TryReadVarint(sub, ref offset, out s.OutputTokens);
            case 0x28: return ProtoPrimitives.TryReadVarint(sub, ref offset, out s.CacheReadTokens);
            case 0x30: return ProtoPrimitives.TryReadVarint(sub, ref offset, out s.CacheWrite5mTokens);
            case 0x38: return ProtoPrimitives.TryReadVarint(sub, ref offset, out s.CacheWrite1hTokens);
            case 0x40: return ProtoPrimitives.TryReadVarint(sub, ref offset, out s.ContextWindowTokens);
            case 0x4A: return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.CostUtf8);
            case 0x50: return ProtoPrimitives.TryReadBool(sub, ref offset, out s.HasCost);
            case 0x58: return ProtoPrimitives.TryReadBool(sub, ref offset, out s.IsTurnTotal);
            default: return ProtoPrimitives.TrySkipField(sub, ref offset, (int)(tag & 0x7));
        }
    }

    private static bool TryDeserializeTranscriptItemSpan(
        in EventHeader h,
        ReadOnlySpan<byte> sub,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TranscriptItemEvent? result)
    {
        TranscriptSlice s = default;
        int offset = 0;
        while (offset < sub.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(sub, ref offset, out ulong tag) || tag == 0 || !TryReadTranscriptField(sub, ref offset, tag, ref s))
            {
                result = null;
                return false;
            }
        }

        result = new TranscriptItemEvent
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            ItemId = ProtoPrimitives.DecodeString(s.ItemId),
            Kind = ProtoPrimitives.DecodeString(s.Kind),
            IsCompleted = s.IsCompleted,
            Text = s.HasText ? ProtoPrimitives.DecodeString(s.Text) : null,
            ToolName = s.HasToolName ? ProtoPrimitives.DecodeString(s.ToolName) : null,
            ToolInputJson = s.HasToolInputJson ? ProtoPrimitives.DecodeString(s.ToolInputJson) : null,
            IsError = s.IsError,
            ToolCallId = s.HasToolCallId ? ProtoPrimitives.DecodeString(s.ToolCallId) : null,
            ParentToolUseId = s.HasParentToolUseId ? ProtoPrimitives.DecodeString(s.ParentToolUseId) : null,
            BlockIndex = s.HasBlockIndex ? s.BlockIndex : null,
        };
        return true;
    }

    private ref struct TranscriptSlice
    {
        public ReadOnlySpan<byte> ItemId;
        public ReadOnlySpan<byte> Kind;
        public bool IsCompleted;
        public ReadOnlySpan<byte> Text;
        public bool HasText;
        public ReadOnlySpan<byte> ToolName;
        public bool HasToolName;
        public ReadOnlySpan<byte> ToolInputJson;
        public bool HasToolInputJson;
        public bool IsError;
        public ReadOnlySpan<byte> ToolCallId;
        public bool HasToolCallId;
        public ReadOnlySpan<byte> ParentToolUseId;
        public bool HasParentToolUseId;
        public int BlockIndex;
        public bool HasBlockIndex;
    }

    private static bool TryReadTranscriptField(ReadOnlySpan<byte> sub, ref int offset, ulong tag, ref TranscriptSlice s)
    {
        switch (tag)
        {
            case 0x0A: return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.ItemId);
            case 0x12: return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.Kind);
            case 0x18: return ProtoPrimitives.TryReadBool(sub, ref offset, out s.IsCompleted);
            case 0x22: s.HasText = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.Text);
            case 0x2A: s.HasToolName = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.ToolName);
            case 0x32: s.HasToolInputJson = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.ToolInputJson);
            case 0x38: return ProtoPrimitives.TryReadBool(sub, ref offset, out s.IsError);
            case 0x42: s.HasToolCallId = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.ToolCallId);
            case 0x4A: s.HasParentToolUseId = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.ParentToolUseId);
            case 0x50: s.HasBlockIndex = true; return ProtoPrimitives.TryReadInt32(sub, ref offset, out s.BlockIndex);
            default: return ProtoPrimitives.TrySkipField(sub, ref offset, (int)(tag & 0x7));
        }
    }

    private static bool TryDeserializeStateChangedSpan(
        in EventHeader h,
        ReadOnlySpan<byte> sub,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SessionStateChangedEvent? result)
    {
        int stateRaw = 0;
        ReadOnlySpan<byte> detail = default;
        bool hasDetail = false;
        ReadOnlySpan<byte> sleepReason = default;
        bool hasSleepReason = false;
        long wakeTicks = 0;
        int wakeOffset = 0;
        bool hasWakeTs = false;

        int offset = 0;
        while (offset < sub.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(sub, ref offset, out ulong tag) || tag == 0)
            {
                result = null;
                return false;
            }

            switch (tag)
            {
                case 0x08:
                    if (!ProtoPrimitives.TryReadInt32(sub, ref offset, out stateRaw)) { result = null; return false; }
                    break;
                case 0x12:
                    hasDetail = true;
                    if (!ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out detail)) { result = null; return false; }
                    break;
                case 0x1A:
                    hasSleepReason = true;
                    if (!ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out sleepReason)) { result = null; return false; }
                    break;
                case 0x22:
                    hasWakeTs = true;
                    if (!ProtoPrimitives.TryReadTimestampField(sub, ref offset, ref wakeTicks, ref wakeOffset)) { result = null; return false; }
                    break;
                default:
                    if (!ProtoPrimitives.TrySkipField(sub, ref offset, (int)(tag & 0x7))) { result = null; return false; }
                    break;
            }
        }

        result = new SessionStateChangedEvent
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            State = ProtoPrimitives.FromSessionStateProto((SessionStateProto)stateRaw),
            Detail = hasDetail ? ProtoPrimitives.DecodeString(detail) : null,
            SleepReason = hasSleepReason ? ProtoPrimitives.DecodeString(sleepReason) : null,
            WakeAtUtc = hasWakeTs ? ProtoPrimitives.FromTimestampTicks(wakeTicks, wakeOffset) : null,
        };
        return true;
    }

    private static bool TryDeserializeNoticeSpan(
        in EventHeader h,
        ReadOnlySpan<byte> sub,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out NoticeEvent? result)
    {
        ReadOnlySpan<byte> level = default;
        ReadOnlySpan<byte> code = default;
        ReadOnlySpan<byte> message = default;
        ReadOnlySpan<byte> dataJson = default;
        bool hasDataJson = false;

        int offset = 0;
        while (offset < sub.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(sub, ref offset, out ulong tag) || tag == 0)
            {
                result = null;
                return false;
            }

            switch (tag)
            {
                case 0x0A:
                    if (!ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out level)) { result = null; return false; }
                    break;
                case 0x12:
                    if (!ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out code)) { result = null; return false; }
                    break;
                case 0x1A:
                    if (!ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out message)) { result = null; return false; }
                    break;
                case 0x22:
                    hasDataJson = true;
                    if (!ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out dataJson)) { result = null; return false; }
                    break;
                default:
                    if (!ProtoPrimitives.TrySkipField(sub, ref offset, (int)(tag & 0x7))) { result = null; return false; }
                    break;
            }
        }

        result = new NoticeEvent
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            Level = ProtoPrimitives.DecodeString(level),
            Code = ProtoPrimitives.DecodeString(code),
            Message = ProtoPrimitives.DecodeString(message),
            DataJson = hasDataJson ? ProtoPrimitives.DecodeString(dataJson) : null,
        };
        return true;
    }

    private static bool TryDeserializeSendAdmittedSpan(
        in EventHeader h,
        ReadOnlySpan<byte> sub,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SendAdmittedEvent? result)
    {
        SendAdmittedSlice s = default;
        int offset = 0;
        while (offset < sub.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(sub, ref offset, out ulong tag) || tag == 0 || !TryReadSendAdmittedField(sub, ref offset, tag, ref s))
            {
                result = null;
                return false;
            }
        }

        result = new SendAdmittedEvent
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            SendKey = ProtoPrimitives.DecodeString(s.SendKey),
            Verb = ProtoPrimitives.DecodeString(s.Verb),
            Text = s.HasText ? ProtoPrimitives.DecodeString(s.Text) : null,
            SenderId = s.HasSenderId ? ProtoPrimitives.DecodeString(s.SenderId) : null,
            HopCount = s.HopCount,
        };
        return true;
    }

    private ref struct SendAdmittedSlice
    {
        public ReadOnlySpan<byte> SendKey;
        public ReadOnlySpan<byte> Verb;
        public ReadOnlySpan<byte> Text;
        public bool HasText;
        public ReadOnlySpan<byte> SenderId;
        public bool HasSenderId;
        public int HopCount;
    }

    private static bool TryReadSendAdmittedField(ReadOnlySpan<byte> sub, ref int offset, ulong tag, ref SendAdmittedSlice s)
    {
        switch (tag)
        {
            case 0x0A: return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.SendKey);
            case 0x12: return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.Verb);
            case 0x1A: s.HasText = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.Text);
            case 0x22: s.HasSenderId = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.SenderId);
            case 0x28: return ProtoPrimitives.TryReadInt32(sub, ref offset, out s.HopCount);
            default: return ProtoPrimitives.TrySkipField(sub, ref offset, (int)(tag & 0x7));
        }
    }

    private static bool TryDeserializeFlowControlSpan(
        in EventHeader h,
        ReadOnlySpan<byte> sub,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FlowControlEvent? result)
    {
        ReadOnlySpan<byte> kind = default;
        ulong headSequence = 0;
        ReadOnlySpan<byte> detail = default;
        bool hasDetail = false;

        int offset = 0;
        while (offset < sub.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(sub, ref offset, out ulong tag) || tag == 0)
            {
                result = null;
                return false;
            }

            switch (tag)
            {
                case 0x0A:
                    if (!ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out kind)) { result = null; return false; }
                    break;
                case 0x10:
                    if (!ProtoPrimitives.TryReadVarint(sub, ref offset, out headSequence)) { result = null; return false; }
                    break;
                case 0x1A:
                    hasDetail = true;
                    if (!ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out detail)) { result = null; return false; }
                    break;
                default:
                    if (!ProtoPrimitives.TrySkipField(sub, ref offset, (int)(tag & 0x7))) { result = null; return false; }
                    break;
            }
        }

        result = new FlowControlEvent
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            Kind = ProtoPrimitives.DecodeString(kind),
            HeadSequence = headSequence,
            Detail = hasDetail ? ProtoPrimitives.DecodeString(detail) : null,
        };
        return true;
    }

    private static bool TryDeserializeAgentProcessSpan(
        in EventHeader h,
        ReadOnlySpan<byte> sub,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AgentProcessEvent? result)
    {
        AgentProcessSlice s = default;
        int offset = 0;
        while (offset < sub.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(sub, ref offset, out ulong tag) || tag == 0 || !TryReadAgentProcessField(sub, ref offset, tag, ref s))
            {
                result = null;
                return false;
            }
        }

        result = new AgentProcessEvent
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            Phase = ProtoPrimitives.DecodeString(s.Phase),
            ProcessId = s.HasProcessId ? s.ProcessId : null,
            ProcessIdentity = s.HasIdentity
                ? new AgentSdk.Abstractions.Hosting.ProcessIdentity(s.IdPid, s.IdStartTicks, s.IdHasHolder ? s.IdHolderPid : null)
                : null,
            VendorSessionId = s.HasVendorSessionId ? ProtoPrimitives.DecodeString(s.VendorSessionId) : null,
            AgentVersion = s.HasAgentVersion ? ProtoPrimitives.DecodeString(s.AgentVersion) : null,
            ExitReason = ProtoPrimitives.FromProcessExitReasonProto((ProcessExitReasonProto)s.ExitReasonRaw),
            ExitCode = s.HasExitCode ? s.ExitCode : null,
        };
        return true;
    }

    private ref struct AgentProcessSlice
    {
        public ReadOnlySpan<byte> Phase;
        public long ProcessId;
        public bool HasProcessId;
        public bool HasIdentity;
        public long IdPid;
        public long IdStartTicks;
        public long IdHolderPid;
        public bool IdHasHolder;
        public ReadOnlySpan<byte> VendorSessionId;
        public bool HasVendorSessionId;
        public ReadOnlySpan<byte> AgentVersion;
        public bool HasAgentVersion;
        public int ExitReasonRaw;
        public int ExitCode;
        public bool HasExitCode;
    }

    private static bool TryReadAgentProcessField(ReadOnlySpan<byte> sub, ref int offset, ulong tag, ref AgentProcessSlice s)
    {
        switch (tag)
        {
            case 0x0A: return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.Phase);
            case 0x10: s.HasProcessId = true; return ProtoPrimitives.TryReadInt64(sub, ref offset, out s.ProcessId);
            case 0x1A: s.HasIdentity = true; return TryReadProcessIdentityField(sub, ref offset, ref s.IdPid, ref s.IdStartTicks, ref s.IdHolderPid, ref s.IdHasHolder);
            case 0x22: s.HasVendorSessionId = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.VendorSessionId);
            case 0x2A: s.HasAgentVersion = true; return ProtoPrimitives.TryReadLengthDelimited(sub, ref offset, out s.AgentVersion);
            case 0x30: return ProtoPrimitives.TryReadInt32(sub, ref offset, out s.ExitReasonRaw);
            case 0x38: s.HasExitCode = true; return ProtoPrimitives.TryReadInt32(sub, ref offset, out s.ExitCode);
            default: return ProtoPrimitives.TrySkipField(sub, ref offset, (int)(tag & 0x7));
        }
    }

    private static bool TryReadProcessIdentityField(
        ReadOnlySpan<byte> data,
        ref int offset,
        ref long processId,
        ref long startTimeUtcTicks,
        ref long holderProcessId,
        ref bool hasHolderProcessId)
    {
        if (!ProtoPrimitives.TryReadLengthDelimited(data, ref offset, out ReadOnlySpan<byte> sub))
        {
            return false;
        }

        int subOffset = 0;
        while (subOffset < sub.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(sub, ref subOffset, out ulong tag) || tag == 0)
            {
                return false;
            }

            switch (tag)
            {
                case 0x08:
                    if (!ProtoPrimitives.TryReadInt64(sub, ref subOffset, out processId)) return false;
                    break;
                case 0x10:
                    if (!ProtoPrimitives.TryReadInt64(sub, ref subOffset, out startTimeUtcTicks)) return false;
                    break;
                case 0x18:
                    hasHolderProcessId = true;
                    if (!ProtoPrimitives.TryReadInt64(sub, ref subOffset, out holderProcessId)) return false;
                    break;
                default:
                    if (!ProtoPrimitives.TrySkipField(sub, ref subOffset, (int)(tag & 0x7))) return false;
                    break;
            }
        }

        return true;
    }

    private static AgentEventEnvelopeProto BuildEnvelope(AgentEvent value)
    {
        AgentEventEnvelopeProto envelope = new()
        {
            SessionId = value.SessionId.Value,
            Sequence = value.Sequence,
            JournalEpoch = value.JournalEpoch,
            WorkerEpoch = value.WorkerEpoch,
            AgentEpoch = value.AgentEpoch,
            SourceLine = value.SourceLine,
            SourceTimestampUtc = ProtoPrimitives.ToTimestamp(value.SourceTimestampUtc),
            PublishedAtUtc = ProtoPrimitives.ToTimestamp(value.PublishedAtUtc),
            EventId = value.EventId,
        };

        AssignEventPayload(value, envelope);
        return envelope;
    }

    private readonly record struct EventHeader(
        SessionId SessionId,
        ulong Sequence,
        string JournalEpoch,
        ulong WorkerEpoch,
        ulong AgentEpoch,
        ulong SourceLine,
        DateTimeOffset SourceTimestampUtc,
        DateTimeOffset PublishedAtUtc,
        string EventId);

    private static EventHeader ReadHeader(AgentEventEnvelopeProto env) =>
        new(
            new SessionId(env.SessionId),
            env.Sequence,
            env.JournalEpoch,
            env.WorkerEpoch,
            env.AgentEpoch,
            env.SourceLine,
            ProtoPrimitives.FromTimestamp(env.SourceTimestampUtc),
            ProtoPrimitives.FromTimestamp(env.PublishedAtUtc),
            env.EventId);

    private static void AssignEventPayload(AgentEvent value, AgentEventEnvelopeProto envelope)
    {
        switch (value)
        {
            case ContentDeltaEvent delta:
                envelope.ContentDelta = ToContentDeltaProto(delta);
                break;
            case TurnEvent turn:
                envelope.Turn = ToTurnProto(turn);
                break;
            case TranscriptItemEvent item:
                envelope.TranscriptItem = ToTranscriptItemProto(item);
                break;
            case SessionStateChangedEvent stateChanged:
                envelope.SessionStateChanged = ToStateChangedProto(stateChanged);
                break;
            case InteractionRequestedEvent requested:
                envelope.InteractionRequested = ToInteractionRequestedProto(requested);
                break;
            case InteractionResolvedEvent resolved:
                envelope.InteractionResolved = ToInteractionResolvedProto(resolved);
                break;
            case SendAdmittedEvent admitted:
                envelope.SendAdmitted = ToSendAdmittedProto(admitted);
                break;
            case UsageObservedEvent usage:
                envelope.UsageObserved = ToUsageObservedProto(usage);
                break;
            case QuotaObservedEvent quota:
                envelope.QuotaObserved = ToQuotaObservedProto(quota);
                break;
            case AgentProcessEvent process:
                envelope.AgentProcess = ToAgentProcessProto(process);
                break;
            case NoticeEvent notice:
                envelope.Notice = ToNoticeProto(notice);
                break;
            case FlowControlEvent flow:
                envelope.FlowControl = ToFlowControlProto(flow);
                break;
            case UnknownAgentEvent unknown:
                envelope.UnknownEvent = ToUnknownEventProto(unknown);
                break;
            default:
                throw new NotSupportedException($"Unsupported AgentEvent type '{value.GetType().FullName}'.");
        }
    }

    private static SessionStateChangedPayloadProto ToStateChangedProto(SessionStateChangedEvent value)
    {
        SessionStateChangedPayloadProto proto = new()
        {
            State = ProtoPrimitives.ToSessionStateProto(value.State),
        };

        if (value.Detail is not null)
        {
            proto.Detail = value.Detail;
        }

        if (value.SleepReason is not null)
        {
            proto.SleepReason = value.SleepReason;
        }

        if (value.WakeAtUtc is { } wakeAtUtc)
        {
            proto.WakeAtUtc = ProtoPrimitives.ToTimestamp(wakeAtUtc);
        }

        return proto;
    }

    private static ContentDeltaPayloadProto ToContentDeltaProto(ContentDeltaEvent value)
    {
        ContentDeltaPayloadProto proto = new()
        {
            ItemId = value.ItemId,
            ByteOffset = value.ByteOffset,
            DeltaText = value.DeltaText,
            Kind = ProtoPrimitives.ToContentDeltaKindProto(value.Kind),
        };

        if (value.ParentToolUseId is not null)
        {
            proto.ParentToolUseId = value.ParentToolUseId;
        }

        return proto;
    }

    private static TurnPayloadProto ToTurnProto(TurnEvent value)
    {
        TurnPayloadProto proto = new()
        {
            TurnId = value.TurnId,
            IsCompleted = value.IsCompleted,
            Outcome = ProtoPrimitives.ToTurnOutcomeProto(value.Outcome),
            DurationMs = value.DurationMs,
        };

        if (value.PromptKey is not null) proto.PromptKey = value.PromptKey;
        if (value.StopReason is not null) proto.StopReason = value.StopReason;
        if (value.QuotaResetAtUtc is { } quotaResetAtUtc) proto.QuotaResetAtUtc = ProtoPrimitives.ToTimestamp(quotaResetAtUtc);
        if (value.StructuredOutputJson is not null) proto.StructuredOutputJson = value.StructuredOutputJson;
        if (value.ResultText is not null) proto.ResultText = value.ResultText;
        if (value.Errors.Count > 0) proto.Errors.AddRange(value.Errors);
        if (value.NumTurns is { } numTurns) proto.NumTurns = numTurns;
        if (value.DurationApiMs is { } durationApiMs) proto.DurationApiMs = durationApiMs;
        if (value.RawSubtype is not null) proto.RawSubtype = value.RawSubtype;
        if (value.TerminalReason is not null) proto.TerminalReason = value.TerminalReason;
        if (value.ApiErrorStatus is { } apiErrorStatus) proto.ApiErrorStatus = apiErrorStatus;
        if (value.ApiErrorType is not null) proto.ApiErrorType = value.ApiErrorType;
        if (value.ApiErrorOrigin is not null) proto.ApiErrorOrigin = value.ApiErrorOrigin;
        if (value.ApiError is not null) proto.ApiError = value.ApiError;
        if (value.SafetyStops is { } safetyStops) proto.SafetyStops = safetyStops;

        return proto;
    }

    private static TranscriptItemPayloadProto ToTranscriptItemProto(TranscriptItemEvent value)
    {
        TranscriptItemPayloadProto proto = new()
        {
            ItemId = value.ItemId,
            Kind = value.Kind,
            IsCompleted = value.IsCompleted,
            IsError = value.IsError,
        };

        if (value.Text is not null)
        {
            proto.Text = value.Text;
        }

        if (value.ToolName is not null)
        {
            proto.ToolName = value.ToolName;
        }

        if (value.ToolInputJson is not null)
        {
            proto.ToolInputJson = value.ToolInputJson;
        }

        if (value.ToolCallId is not null)
        {
            proto.ToolCallId = value.ToolCallId;
        }

        if (value.ParentToolUseId is not null)
        {
            proto.ParentToolUseId = value.ParentToolUseId;
        }

        if (value.BlockIndex is { } blockIndex)
        {
            proto.BlockIndex = blockIndex;
        }

        return proto;
    }

    private static InteractionRequestedPayloadProto ToInteractionRequestedProto(InteractionRequestedEvent value)
    {
        InteractionRequestedPayloadProto proto = new()
        {
            InteractionId = value.InteractionId,
            Kind = value.Kind,
            Title = value.Title,
        };

        if (value.PayloadJson is not null)
        {
            proto.PayloadJson = value.PayloadJson;
        }

        ProtoPrimitives.AppendInteractionOptions(value.Options, proto.Options);
        return proto;
    }

    private static InteractionResolvedPayloadProto ToInteractionResolvedProto(InteractionResolvedEvent value)
    {
        InteractionResolvedPayloadProto proto = new()
        {
            InteractionId = value.InteractionId,
            Outcome = value.Outcome,
        };

        if (value.OptionId is not null)
        {
            proto.OptionId = value.OptionId;
        }

        if (value.ResolvedBy is not null)
        {
            proto.ResolvedBy = value.ResolvedBy;
        }

        if (value.FeedbackJson is not null)
        {
            proto.FeedbackJson = value.FeedbackJson;
        }

        return proto;
    }

    private static SendAdmittedPayloadProto ToSendAdmittedProto(SendAdmittedEvent value)
    {
        SendAdmittedPayloadProto proto = new()
        {
            SendKey = value.SendKey,
            Verb = value.Verb,
            HopCount = value.HopCount,
        };

        if (value.Text is not null)
        {
            proto.Text = value.Text;
        }

        if (value.SenderId is not null)
        {
            proto.SenderId = value.SenderId;
        }

        return proto;
    }

    private static UsageObservedPayloadProto ToUsageObservedProto(UsageObservedEvent value)
    {
        UsageObservedPayloadProto proto = new()
        {
            TurnId = value.TurnId,
            Model = value.Model,
            InputTokens = value.InputTokens,
            OutputTokens = value.OutputTokens,
            CacheReadTokens = value.CacheReadTokens,
            CacheWrite5MTokens = value.CacheWrite5mTokens,
            CacheWrite1HTokens = value.CacheWrite1hTokens,
            ContextWindowTokens = value.ContextWindowTokens,
            IsTurnTotal = value.IsTurnTotal,
        };

        if (value.EstimatedCostUsd is { } cost)
        {
            proto.HasEstimatedCostUsd = true;
            proto.EstimatedCostUsd = ProtoPrimitives.FormatDecimal(cost);
        }

        return proto;
    }

    private static QuotaObservedPayloadProto ToQuotaObservedProto(QuotaObservedEvent value)
    {
        QuotaObservedPayloadProto proto = new()
        {
            Provider = value.Provider.Value,
            AccountId = value.AccountId.Value,
            Status = value.Status,
        };

        if (value.LimitingWindow is not null)
        {
            proto.LimitingWindow = value.LimitingWindow;
        }

        if (value.Utilization is { } utilization)
        {
            proto.Utilization = utilization;
        }

        if (value.ResetsAtUtc is { } resetsAtUtc)
        {
            proto.ResetsAtUtc = ProtoPrimitives.ToTimestamp(resetsAtUtc);
        }

        return proto;
    }

    private static AgentProcessPayloadProto ToAgentProcessProto(AgentProcessEvent value)
    {
        AgentProcessPayloadProto proto = new()
        {
            Phase = value.Phase,
            ExitReason = ProtoPrimitives.ToProcessExitReasonProto(value.ExitReason),
        };

        if (value.ProcessId is { } processId)
        {
            proto.ProcessId = processId;
        }

        if (value.ProcessIdentity is { } identity)
        {
            proto.ProcessIdentity = ProtoPrimitives.ToProcessIdentityProto(identity);
        }

        if (value.VendorSessionId is not null)
        {
            proto.VendorSessionId = value.VendorSessionId;
        }

        if (value.AgentVersion is not null)
        {
            proto.AgentVersion = value.AgentVersion;
        }

        if (value.ExitCode is { } exitCode)
        {
            proto.ExitCode = exitCode;
        }

        return proto;
    }

    private static NoticePayloadProto ToNoticeProto(NoticeEvent value)
    {
        NoticePayloadProto proto = new()
        {
            Level = value.Level,
            Code = value.Code,
            Message = value.Message,
        };

        if (value.DataJson is not null)
        {
            proto.DataJson = value.DataJson;
        }

        return proto;
    }

    private static FlowControlPayloadProto ToFlowControlProto(FlowControlEvent value)
    {
        FlowControlPayloadProto proto = new()
        {
            Kind = value.Kind,
            HeadSequence = value.HeadSequence,
        };

        if (value.Detail is not null)
        {
            proto.Detail = value.Detail;
        }

        return proto;
    }

    private static UnknownEventPayloadProto ToUnknownEventProto(UnknownAgentEvent value)
    {
        UnknownEventPayloadProto proto = new()
        {
            RawDiscriminator = value.RawDiscriminator,
        };

        if (value.RawPayloadJson is not null)
        {
            proto.RawPayloadJson = value.RawPayloadJson;
        }

        return proto;
    }

    private static SessionStateChangedEvent FromStateChanged(in EventHeader h, SessionStateChangedPayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            State = ProtoPrimitives.FromSessionStateProto(payload.State),
            Detail = payload.HasDetail ? payload.Detail : null,
            SleepReason = payload.HasSleepReason ? payload.SleepReason : null,
            WakeAtUtc = ProtoPrimitives.FromOptionalTimestamp(payload.WakeAtUtc),
        };

    private static TurnEvent FromTurn(in EventHeader h, TurnPayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            TurnId = payload.TurnId,
            IsCompleted = payload.IsCompleted,
            PromptKey = payload.HasPromptKey ? payload.PromptKey : null,
            Outcome = ProtoPrimitives.FromTurnOutcomeProto(payload.Outcome),
            StopReason = payload.HasStopReason ? payload.StopReason : null,
            DurationMs = payload.DurationMs,
            QuotaResetAtUtc = ProtoPrimitives.FromOptionalTimestamp(payload.QuotaResetAtUtc),
            StructuredOutputJson = payload.HasStructuredOutputJson ? payload.StructuredOutputJson : null,
            ResultText = payload.HasResultText ? payload.ResultText : null,
            Errors = payload.Errors.Count == 0 ? Array.Empty<string>() : [.. payload.Errors],
            NumTurns = payload.HasNumTurns ? payload.NumTurns : null,
            DurationApiMs = payload.HasDurationApiMs ? payload.DurationApiMs : null,
            RawSubtype = payload.HasRawSubtype ? payload.RawSubtype : null,
            TerminalReason = payload.HasTerminalReason ? payload.TerminalReason : null,
            ApiErrorStatus = payload.HasApiErrorStatus ? payload.ApiErrorStatus : null,
            ApiErrorType = payload.HasApiErrorType ? payload.ApiErrorType : null,
            ApiErrorOrigin = payload.HasApiErrorOrigin ? payload.ApiErrorOrigin : null,
            ApiError = payload.HasApiError ? payload.ApiError : null,
            SafetyStops = payload.HasSafetyStops ? payload.SafetyStops : null,
        };

    private static TranscriptItemEvent FromTranscriptItem(in EventHeader h, TranscriptItemPayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            ItemId = payload.ItemId,
            Kind = payload.Kind,
            IsCompleted = payload.IsCompleted,
            Text = payload.HasText ? payload.Text : null,
            ToolName = payload.HasToolName ? payload.ToolName : null,
            ToolInputJson = payload.HasToolInputJson ? payload.ToolInputJson : null,
            IsError = payload.IsError,
            ToolCallId = payload.HasToolCallId ? payload.ToolCallId : null,
            ParentToolUseId = payload.HasParentToolUseId ? payload.ParentToolUseId : null,
            BlockIndex = payload.HasBlockIndex ? payload.BlockIndex : null,
        };

    private static ContentDeltaEvent FromContentDelta(in EventHeader h, ContentDeltaPayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            ItemId = payload.ItemId,
            ByteOffset = payload.ByteOffset,
            DeltaText = payload.DeltaText,
            Kind = ProtoPrimitives.FromContentDeltaKindProto(payload.Kind),
            ParentToolUseId = payload.HasParentToolUseId ? payload.ParentToolUseId : null,
        };

    private static InteractionRequestedEvent FromInteractionRequested(in EventHeader h, InteractionRequestedPayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            InteractionId = payload.InteractionId,
            Kind = payload.Kind,
            Title = payload.Title,
            PayloadJson = payload.HasPayloadJson ? payload.PayloadJson : null,
            Options = ProtoPrimitives.FromInteractionOptions(payload.Options),
        };

    private static InteractionResolvedEvent FromInteractionResolved(in EventHeader h, InteractionResolvedPayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            InteractionId = payload.InteractionId,
            Outcome = payload.Outcome,
            OptionId = payload.HasOptionId ? payload.OptionId : null,
            ResolvedBy = payload.HasResolvedBy ? payload.ResolvedBy : null,
            FeedbackJson = payload.HasFeedbackJson ? payload.FeedbackJson : null,
        };

    private static SendAdmittedEvent FromSendAdmitted(in EventHeader h, SendAdmittedPayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            SendKey = payload.SendKey,
            Verb = payload.Verb,
            Text = payload.HasText ? payload.Text : null,
            SenderId = payload.HasSenderId ? payload.SenderId : null,
            HopCount = payload.HopCount,
        };

    private static UsageObservedEvent FromUsageObserved(in EventHeader h, UsageObservedPayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            TurnId = payload.TurnId,
            Model = payload.Model,
            InputTokens = payload.InputTokens,
            OutputTokens = payload.OutputTokens,
            CacheReadTokens = payload.CacheReadTokens,
            CacheWrite5mTokens = payload.CacheWrite5MTokens,
            CacheWrite1hTokens = payload.CacheWrite1HTokens,
            ContextWindowTokens = payload.ContextWindowTokens,
            EstimatedCostUsd = payload.HasEstimatedCostUsd
                ? ProtoPrimitives.ParseRequiredDecimal(payload.EstimatedCostUsd, nameof(UsageObservedEvent.EstimatedCostUsd))
                : null,
            IsTurnTotal = payload.IsTurnTotal,
        };

    private static QuotaObservedEvent FromQuotaObserved(in EventHeader h, QuotaObservedPayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            Provider = new AgentProviderId(payload.Provider),
            AccountId = new AccountId(payload.AccountId),
            Status = payload.Status,
            LimitingWindow = payload.HasLimitingWindow ? payload.LimitingWindow : null,
            Utilization = payload.HasUtilization ? payload.Utilization : null,
            ResetsAtUtc = ProtoPrimitives.FromOptionalTimestamp(payload.ResetsAtUtc),
        };

    private static AgentProcessEvent FromAgentProcess(in EventHeader h, AgentProcessPayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            Phase = payload.Phase,
            ProcessId = payload.HasProcessId ? payload.ProcessId : null,
            ProcessIdentity = payload.ProcessIdentity is null ? null : ProtoPrimitives.FromProcessIdentityProto(payload.ProcessIdentity),
            VendorSessionId = payload.HasVendorSessionId ? payload.VendorSessionId : null,
            AgentVersion = payload.HasAgentVersion ? payload.AgentVersion : null,
            ExitReason = ProtoPrimitives.FromProcessExitReasonProto(payload.ExitReason),
            ExitCode = payload.HasExitCode ? payload.ExitCode : null,
        };

    private static NoticeEvent FromNotice(in EventHeader h, NoticePayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            Level = payload.Level,
            Code = payload.Code,
            Message = payload.Message,
            DataJson = payload.HasDataJson ? payload.DataJson : null,
        };

    private static FlowControlEvent FromFlowControl(in EventHeader h, FlowControlPayloadProto payload) =>
        new()
        {
            SessionId = h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = h.EventId,
            Kind = payload.Kind,
            HeadSequence = payload.HeadSequence,
            Detail = payload.HasDetail ? payload.Detail : null,
        };

    private static UnknownAgentEvent FromUnknownEvent(in EventHeader h, UnknownEventPayloadProto payload)
    {
        ProtoPrimitives.RecordUnknownEvent(payload.RawDiscriminator);
        return new UnknownAgentEvent
        {
            SessionId = string.IsNullOrWhiteSpace(h.SessionId.Value) ? new SessionId("unknown") : h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = string.IsNullOrWhiteSpace(h.JournalEpoch) ? "unknown" : h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = string.IsNullOrWhiteSpace(h.EventId) ? "unknown" : h.EventId,
            RawDiscriminator = payload.RawDiscriminator,
            RawPayloadJson = payload.HasRawPayloadJson ? payload.RawPayloadJson : null,
        };
    }

    private static UnknownAgentEvent FromUnrecognizedEnvelope(
        in EventHeader h,
        int? unknownFieldNumber,
        AgentEventEnvelopeProto.PayloadOneofCase payloadCase,
        ReadOnlySpan<byte> payload)
    {
        string discriminator = unknownFieldNumber is { } fieldNumber
            ? $"protobuf:field_{fieldNumber}"
            : payloadCase == AgentEventEnvelopeProto.PayloadOneofCase.None
                ? "protobuf:payload_none"
                : $"protobuf:{payloadCase}";

        ProtoPrimitives.RecordUnknownEvent(discriminator);
        string rawPayloadJson = $"{{\"encoding\":\"base64\",\"payload\":\"{Convert.ToBase64String(payload)}\"}}";

        return new UnknownAgentEvent
        {
            SessionId = string.IsNullOrWhiteSpace(h.SessionId.Value) ? new SessionId("unknown") : h.SessionId,
            Sequence = h.Sequence,
            JournalEpoch = string.IsNullOrWhiteSpace(h.JournalEpoch) ? "unknown" : h.JournalEpoch,
            WorkerEpoch = h.WorkerEpoch,
            AgentEpoch = h.AgentEpoch,
            SourceLine = h.SourceLine,
            SourceTimestampUtc = h.SourceTimestampUtc,
            PublishedAtUtc = h.PublishedAtUtc,
            EventId = string.IsNullOrWhiteSpace(h.EventId) ? "unknown" : h.EventId,
            RawDiscriminator = discriminator,
            RawPayloadJson = rawPayloadJson,
        };
    }
}
