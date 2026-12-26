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

        if (value is ContentDeltaEvent delta)
        {
            int size = ProtoPrimitives.ComputeContentDeltaEnvelopeSize(delta);
            byte[] buffer = new byte[size];
            ProtoPrimitives.WriteContentDeltaFast(buffer, delta);
            return buffer;
        }

        return BuildEnvelope(value).ToByteArray();
    }

    public static void SerializeEvent(AgentEvent value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);

        if (value is ContentDeltaEvent delta)
        {
            int size = ProtoPrimitives.ComputeContentDeltaEnvelopeSize(delta);
            Span<byte> destination = writer.GetSpan(size);
            ProtoPrimitives.WriteContentDeltaFast(destination[..size], delta);
            writer.Advance(size);
            return;
        }

        BuildEnvelope(value).WriteTo(writer);
    }

    public static AgentEvent DeserializeEvent(ReadOnlySpan<byte> payload)
    {
        if (TryDeserializeContentDeltaFast(payload, out ContentDeltaEvent? delta))
        {
            return delta;
        }

        AgentEventEnvelopeProto envelope = AgentEventEnvelopeProto.Parser.ParseFrom(payload);
        EventHeader header = ReadHeader(envelope);

        return envelope.PayloadCase switch
        {
            AgentEventEnvelopeProto.PayloadOneofCase.ContentDelta => FromContentDelta(header, envelope.ContentDelta),
            AgentEventEnvelopeProto.PayloadOneofCase.Turn => FromTurn(header, envelope.Turn),
            AgentEventEnvelopeProto.PayloadOneofCase.TranscriptItem => FromTranscriptItem(header, envelope.TranscriptItem),
            AgentEventEnvelopeProto.PayloadOneofCase.SessionStateChanged => FromStateChanged(header, envelope.SessionStateChanged),
            AgentEventEnvelopeProto.PayloadOneofCase.InteractionRequested => FromInteractionRequested(header, envelope.InteractionRequested),
            AgentEventEnvelopeProto.PayloadOneofCase.InteractionResolved => FromInteractionResolved(header, envelope.InteractionResolved),
            AgentEventEnvelopeProto.PayloadOneofCase.SendAdmitted => FromSendAdmitted(header, envelope.SendAdmitted),
            AgentEventEnvelopeProto.PayloadOneofCase.UsageObserved => FromUsageObserved(header, envelope.UsageObserved),
            AgentEventEnvelopeProto.PayloadOneofCase.QuotaObserved => FromQuotaObserved(header, envelope.QuotaObserved),
            AgentEventEnvelopeProto.PayloadOneofCase.AgentProcess => FromAgentProcess(header, envelope.AgentProcess),
            AgentEventEnvelopeProto.PayloadOneofCase.Notice => FromNotice(header, envelope.Notice),
            AgentEventEnvelopeProto.PayloadOneofCase.FlowControl => FromFlowControl(header, envelope.FlowControl),
            AgentEventEnvelopeProto.PayloadOneofCase.UnknownEvent => FromUnknownEvent(header, envelope.UnknownEvent),
            _ => FromUnrecognizedEnvelope(header, envelope.PayloadCase, payload),
        };
    }

    private struct ContentDeltaFields
    {
        public string SessionId;
        public ulong Sequence;
        public string JournalEpoch;
        public ulong WorkerEpoch;
        public ulong AgentEpoch;
        public ulong SourceLine;
        public long SrcTicks;
        public int SrcOffset;
        public bool HasSrcTs;
        public long PubTicks;
        public int PubOffset;
        public bool HasPubTs;
        public string EventId;
        public string ItemId;
        public ulong ByteOffset;
        public string DeltaText;
        public bool HasDelta;

        public readonly ContentDeltaEvent Build() => new()
        {
            SessionId = new SessionId(SessionId),
            Sequence = Sequence,
            JournalEpoch = JournalEpoch,
            WorkerEpoch = WorkerEpoch,
            AgentEpoch = AgentEpoch,
            SourceLine = SourceLine,
            SourceTimestampUtc = HasSrcTs ? ProtoPrimitives.FromTimestampTicks(SrcTicks, SrcOffset) : default,
            PublishedAtUtc = HasPubTs ? ProtoPrimitives.FromTimestampTicks(PubTicks, PubOffset) : default,
            EventId = EventId,
            ItemId = ItemId,
            ByteOffset = ByteOffset,
            DeltaText = DeltaText,
        };
    }

    private static bool TryDeserializeContentDeltaFast(
        ReadOnlySpan<byte> payload,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ContentDeltaEvent? result)
    {
        ContentDeltaFields fields = new()
        {
            SessionId = string.Empty,
            JournalEpoch = string.Empty,
            EventId = string.Empty,
            ItemId = string.Empty,
            DeltaText = string.Empty,
        };

        int offset = 0;
        while (offset < payload.Length)
        {
            if (!ProtoPrimitives.TryReadVarint(payload, ref offset, out ulong tag)
                || tag == 0
                || !TryReadContentDeltaEnvelopeField(payload, ref offset, tag, ref fields))
            {
                result = null;
                return false;
            }
        }

        if (!fields.HasDelta)
        {
            result = null;
            return false;
        }

        result = fields.Build();
        return true;
    }

    private static bool TryReadContentDeltaEnvelopeField(
        ReadOnlySpan<byte> payload,
        ref int offset,
        ulong tag,
        ref ContentDeltaFields f)
    {
        switch (tag)
        {
            case 0x0A: return ProtoPrimitives.TryReadString(payload, ref offset, out f.SessionId);
            case 0x10: return ProtoPrimitives.TryReadVarint(payload, ref offset, out f.Sequence);
            case 0x1A: return ProtoPrimitives.TryReadString(payload, ref offset, out f.JournalEpoch);
            case 0x20: return ProtoPrimitives.TryReadVarint(payload, ref offset, out f.WorkerEpoch);
            case 0x28: return ProtoPrimitives.TryReadVarint(payload, ref offset, out f.AgentEpoch);
            case 0x30: return ProtoPrimitives.TryReadVarint(payload, ref offset, out f.SourceLine);
            case 0x3A:
                f.HasSrcTs = true;
                return TryReadTimestampField(payload, ref offset, ref f.SrcTicks, ref f.SrcOffset);
            case 0x42:
                f.HasPubTs = true;
                return TryReadTimestampField(payload, ref offset, ref f.PubTicks, ref f.PubOffset);
            case 0x4A: return ProtoPrimitives.TryReadString(payload, ref offset, out f.EventId);
            case 0x6A:
                f.HasDelta = true;
                return TryReadContentDeltaField(payload, ref offset, ref f.ItemId, ref f.ByteOffset, ref f.DeltaText);
            default:
                int fieldNumber = (int)(tag >> 3);
                return fieldNumber is not (>= 10 and <= 22)
                    && ProtoPrimitives.TrySkipField(payload, ref offset, (int)(tag & 0x7));
        }
    }

    private static bool TryReadTimestampField(
        ReadOnlySpan<byte> payload,
        ref int offset,
        ref long utcTicks,
        ref int offsetMinutes)
    {
        if (!ProtoPrimitives.TryReadLengthDelimited(payload, ref offset, out ReadOnlySpan<byte> sub))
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
                    if (!ProtoPrimitives.TryReadVarint(sub, ref subOffset, out ulong rawTicks))
                    {
                        return false;
                    }
                    utcTicks = unchecked((long)rawTicks);
                    break;
                case 0x10:
                    if (!ProtoPrimitives.TryReadVarint(sub, ref subOffset, out ulong rawMinutes))
                    {
                        return false;
                    }
                    offsetMinutes = unchecked((int)rawMinutes);
                    break;
                default:
                    if (!ProtoPrimitives.TrySkipField(sub, ref subOffset, (int)(tag & 0x7)))
                    {
                        return false;
                    }
                    break;
            }
        }

        return true;
    }

    private static bool TryReadContentDeltaField(
        ReadOnlySpan<byte> payload,
        ref int offset,
        ref string itemId,
        ref ulong byteOffset,
        ref string deltaText)
    {
        if (!ProtoPrimitives.TryReadLengthDelimited(payload, ref offset, out ReadOnlySpan<byte> sub))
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
                case 0x0A:
                    if (!ProtoPrimitives.TryReadString(sub, ref subOffset, out itemId))
                    {
                        return false;
                    }
                    break;
                case 0x10:
                    if (!ProtoPrimitives.TryReadVarint(sub, ref subOffset, out byteOffset))
                    {
                        return false;
                    }
                    break;
                case 0x1A:
                    if (!ProtoPrimitives.TryReadString(sub, ref subOffset, out deltaText))
                    {
                        return false;
                    }
                    break;
                default:
                    if (!ProtoPrimitives.TrySkipField(sub, ref subOffset, (int)(tag & 0x7)))
                    {
                        return false;
                    }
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
                envelope.ContentDelta = new ContentDeltaPayloadProto
                {
                    ItemId = delta.ItemId,
                    ByteOffset = delta.ByteOffset,
                    DeltaText = delta.DeltaText,
                };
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

    private static TurnPayloadProto ToTurnProto(TurnEvent value)
    {
        TurnPayloadProto proto = new()
        {
            TurnId = value.TurnId,
            IsCompleted = value.IsCompleted,
            Outcome = ProtoPrimitives.ToTurnOutcomeProto(value.Outcome),
            DurationMs = value.DurationMs,
        };

        if (value.PromptKey is not null)
        {
            proto.PromptKey = value.PromptKey;
        }

        if (value.StopReason is not null)
        {
            proto.StopReason = value.StopReason;
        }

        if (value.QuotaResetAtUtc is { } quotaResetAtUtc)
        {
            proto.QuotaResetAtUtc = ProtoPrimitives.ToTimestamp(quotaResetAtUtc);
        }

        if (value.StructuredOutputJson is not null)
        {
            proto.StructuredOutputJson = value.StructuredOutputJson;
        }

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

    private static SessionStateChangedEvent FromStateChanged(EventHeader h, SessionStateChangedPayloadProto payload) =>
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

    private static TurnEvent FromTurn(EventHeader h, TurnPayloadProto payload) =>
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
        };

    private static TranscriptItemEvent FromTranscriptItem(EventHeader h, TranscriptItemPayloadProto payload) =>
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
        };

    private static ContentDeltaEvent FromContentDelta(EventHeader h, ContentDeltaPayloadProto payload) =>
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
        };

    private static InteractionRequestedEvent FromInteractionRequested(EventHeader h, InteractionRequestedPayloadProto payload) =>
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

    private static InteractionResolvedEvent FromInteractionResolved(EventHeader h, InteractionResolvedPayloadProto payload) =>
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

    private static SendAdmittedEvent FromSendAdmitted(EventHeader h, SendAdmittedPayloadProto payload) =>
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

    private static UsageObservedEvent FromUsageObserved(EventHeader h, UsageObservedPayloadProto payload) =>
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

    private static QuotaObservedEvent FromQuotaObserved(EventHeader h, QuotaObservedPayloadProto payload) =>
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

    private static AgentProcessEvent FromAgentProcess(EventHeader h, AgentProcessPayloadProto payload) =>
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

    private static NoticeEvent FromNotice(EventHeader h, NoticePayloadProto payload) =>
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

    private static FlowControlEvent FromFlowControl(EventHeader h, FlowControlPayloadProto payload) =>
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

    private static UnknownAgentEvent FromUnknownEvent(EventHeader h, UnknownEventPayloadProto payload)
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
        EventHeader h,
        AgentEventEnvelopeProto.PayloadOneofCase payloadCase,
        ReadOnlySpan<byte> payload)
    {
        int? unknownFieldNumber = ProtoPrimitives.FindFirstUnknownFieldNumber(payload, maxKnownFieldNumber: 22);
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
