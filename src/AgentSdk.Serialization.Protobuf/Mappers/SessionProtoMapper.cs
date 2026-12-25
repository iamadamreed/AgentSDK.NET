using System.Globalization;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Serialization.Protobuf.Generated.Session.V1;
using Google.Protobuf;

namespace AgentSdk.Serialization.Protobuf.Mappers;

internal static class SessionProtoMapper
{
    public static byte[] SerializeEvent(AgentEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);

        AgentEventEnvelopeProto envelope = new()
        {
            SessionId = value.SessionId.Value,
            Sequence = value.Sequence,
            JournalEpoch = value.JournalEpoch,
            WorkerEpoch = value.WorkerEpoch,
            AgentEpoch = value.AgentEpoch,
            SourceLine = value.SourceLine,
            SourceTimestampUtc = ToTimestamp(value.SourceTimestampUtc),
            PublishedAtUtc = ToTimestamp(value.PublishedAtUtc),
            EventId = value.EventId,
        };

        AssignEventPayload(value, envelope);
        return envelope.ToByteArray();
    }

    public static AgentEvent DeserializeEvent(ReadOnlySpan<byte> payload)
    {
        AgentEventEnvelopeProto envelope = AgentEventEnvelopeProto.Parser.ParseFrom(payload);

        return envelope.PayloadCase switch
        {
            AgentEventEnvelopeProto.PayloadOneofCase.SessionStateChanged => FromStateChanged(envelope, envelope.SessionStateChanged),
            AgentEventEnvelopeProto.PayloadOneofCase.Turn => FromTurn(envelope, envelope.Turn),
            AgentEventEnvelopeProto.PayloadOneofCase.TranscriptItem => FromTranscriptItem(envelope, envelope.TranscriptItem),
            AgentEventEnvelopeProto.PayloadOneofCase.ContentDelta => FromContentDelta(envelope, envelope.ContentDelta),
            AgentEventEnvelopeProto.PayloadOneofCase.InteractionRequested => FromInteractionRequested(envelope, envelope.InteractionRequested),
            AgentEventEnvelopeProto.PayloadOneofCase.InteractionResolved => FromInteractionResolved(envelope, envelope.InteractionResolved),
            AgentEventEnvelopeProto.PayloadOneofCase.SendAdmitted => FromSendAdmitted(envelope, envelope.SendAdmitted),
            AgentEventEnvelopeProto.PayloadOneofCase.UsageObserved => FromUsageObserved(envelope, envelope.UsageObserved),
            AgentEventEnvelopeProto.PayloadOneofCase.QuotaObserved => FromQuotaObserved(envelope, envelope.QuotaObserved),
            AgentEventEnvelopeProto.PayloadOneofCase.AgentProcess => FromAgentProcess(envelope, envelope.AgentProcess),
            AgentEventEnvelopeProto.PayloadOneofCase.Notice => FromNotice(envelope, envelope.Notice),
            AgentEventEnvelopeProto.PayloadOneofCase.FlowControl => FromFlowControl(envelope, envelope.FlowControl),
            AgentEventEnvelopeProto.PayloadOneofCase.UnknownEvent => FromUnknownEvent(envelope, envelope.UnknownEvent),
            _ => FromUnrecognizedEnvelope(envelope, payload),
        };
    }

    public static byte[] SerializeSnapshot(SessionSnapshot value)
    {
        ArgumentNullException.ThrowIfNull(value);

        SessionSnapshotProto proto = CreateSnapshotProtoBase(value);
        PopulateSnapshotOptionals(value, proto);

        foreach (KeyValuePair<string, PendingInteraction> entry in value.PendingInteractions)
        {
            proto.PendingInteractions.Add(entry.Key, ToPendingInteractionProto(entry.Value));
        }

        proto.AdmittedSendKeys.AddRange(value.AdmittedSendKeys);
        return proto.ToByteArray();
    }

    public static SessionSnapshot DeserializeSnapshot(ReadOnlySpan<byte> payload)
    {
        SessionSnapshotProto proto = SessionSnapshotProto.Parser.ParseFrom(payload);

        return new SessionSnapshot
        {
            SessionId = new SessionId(proto.SessionId),
            Provider = new AgentProviderId(proto.Provider),
            RunId = proto.HasRunId ? new RunId(proto.RunId) : null,
            AgentSlug = proto.HasAgentSlug ? proto.AgentSlug : null,
            AccountId = proto.HasAccountId ? new AccountId(proto.AccountId) : null,
            State = FromSessionStateProto(proto.State),
            LastSequence = proto.LastSequence,
            JournalEpoch = proto.JournalEpoch,
            WorkerEpoch = proto.WorkerEpoch,
            AgentEpoch = proto.AgentEpoch,
            VendorSessionId = proto.HasVendorSessionId ? proto.VendorSessionId : null,
            ActiveTurnId = proto.HasActiveTurnId ? proto.ActiveTurnId : null,
            CompletedTurns = proto.CompletedTurns,
            TotalInputTokens = proto.TotalInputTokens,
            TotalOutputTokens = proto.TotalOutputTokens,
            TotalCacheReadTokens = proto.TotalCacheReadTokens,
            TotalCacheWriteTokens = proto.TotalCacheWriteTokens,
            TotalSpentUsd = ParseRequiredDecimalOrDefault(proto.TotalSpentUsd, nameof(SessionSnapshot.TotalSpentUsd)),
            LastCacheReadRatio = proto.LastCacheReadRatio,
            SleepReason = proto.HasSleepReason ? proto.SleepReason : null,
            WakeAtUtc = FromOptionalTimestamp(proto.WakeAtUtc),
            PendingInteractions = FromPendingInteractionsMap(proto.PendingInteractions),
            AdmittedSendKeys = FromAdmittedSendKeys(proto.AdmittedSendKeys),
            LastDetail = proto.HasLastDetail ? proto.LastDetail : null,
            UpdatedAtUtc = FromTimestamp(proto.UpdatedAtUtc),
            ParentSessionId = proto.HasParentSessionId ? new SessionId(proto.ParentSessionId) : null,
            Depth = proto.Depth,
            ActiveProcess = proto.ActiveProcess is null ? null : FromProcessIdentityProto(proto.ActiveProcess),
            LastProcessedSourceLine = proto.LastProcessedSourceLine,
            ConsecutiveProcessFailures = proto.ConsecutiveProcessFailures,
        };
    }

    public static byte[] SerializeSummary(SessionSummary value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return ToSummaryProto(value).ToByteArray();
    }

    public static SessionSummary DeserializeSummary(ReadOnlySpan<byte> payload) =>
        FromSummaryProto(SessionSummaryProto.Parser.ParseFrom(payload));

    public static byte[] SerializeSummaryList(IReadOnlyList<SessionSummary> value)
    {
        ArgumentNullException.ThrowIfNull(value);

        SessionSummaryListProto proto = new();
        for (int i = 0; i < value.Count; i++)
        {
            proto.Items.Add(ToSummaryProto(value[i]));
        }

        return proto.ToByteArray();
    }

    public static List<SessionSummary> DeserializeSummaryList(ReadOnlySpan<byte> payload)
    {
        SessionSummaryListProto proto = SessionSummaryListProto.Parser.ParseFrom(payload);
        List<SessionSummary> result = new(proto.Items.Count);
        for (int i = 0; i < proto.Items.Count; i++)
        {
            result.Add(FromSummaryProto(proto.Items[i]));
        }

        return result;
    }

    public static byte[] SerializeFilter(SessionFilter value)
    {
        ArgumentNullException.ThrowIfNull(value);

        SessionFilterProto proto = new();
        if (value.Provider is { } provider)
        {
            proto.Provider = provider.Value;
        }

        if (value.AgentSlug is not null)
        {
            proto.AgentSlug = value.AgentSlug;
        }

        if (value.State is { } state)
        {
            proto.State = ToSessionStateProto(state);
        }

        if (value.RunId is { } runId)
        {
            proto.RunId = runId.Value;
        }

        return proto.ToByteArray();
    }

    public static SessionFilter DeserializeFilter(ReadOnlySpan<byte> payload)
    {
        SessionFilterProto proto = SessionFilterProto.Parser.ParseFrom(payload);
        return new SessionFilter
        {
            Provider = proto.HasProvider ? new AgentProviderId(proto.Provider) : null,
            AgentSlug = proto.HasAgentSlug ? proto.AgentSlug : null,
            State = proto.HasState ? FromSessionStateProto(proto.State) : null,
            RunId = proto.HasRunId ? new RunId(proto.RunId) : null,
        };
    }

    public static byte[] SerializeTurnResult(TurnResult value)
    {
        ArgumentNullException.ThrowIfNull(value);

        TurnResultProto proto = new()
        {
            SessionId = value.SessionId.Value,
            TurnId = value.TurnId,
            SendKey = value.SendKey,
            Outcome = ToTurnOutcomeProto(value.Outcome),
            ResponseText = value.ResponseText,
            DurationMs = value.DurationMs,
            Usage = ToTurnUsageProto(value.Usage),
        };

        if (value.StructuredOutputJson is not null)
        {
            proto.StructuredOutputJson = value.StructuredOutputJson;
        }

        for (int i = 0; i < value.PendingInteractions.Count; i++)
        {
            proto.PendingInteractions.Add(ToPendingInteractionProto(value.PendingInteractions[i]));
        }

        return proto.ToByteArray();
    }

    public static TurnResult DeserializeTurnResult(ReadOnlySpan<byte> payload)
    {
        TurnResultProto proto = TurnResultProto.Parser.ParseFrom(payload);
        PendingInteraction[] interactions = proto.PendingInteractions.Count == 0
            ? []
            : new PendingInteraction[proto.PendingInteractions.Count];

        for (int i = 0; i < proto.PendingInteractions.Count; i++)
        {
            interactions[i] = FromPendingInteractionProto(proto.PendingInteractions[i]);
        }

        return new TurnResult
        {
            SessionId = new SessionId(proto.SessionId),
            TurnId = proto.TurnId,
            SendKey = proto.SendKey,
            Outcome = FromTurnOutcomeProto(proto.Outcome),
            ResponseText = proto.ResponseText,
            StructuredOutputJson = proto.HasStructuredOutputJson ? proto.StructuredOutputJson : null,
            DurationMs = proto.DurationMs,
            Usage = proto.Usage is null ? new TurnUsage() : FromTurnUsageProto(proto.Usage),
            PendingInteractions = interactions,
        };
    }

    public static byte[] SerializeTurnUsage(TurnUsage value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return ToTurnUsageProto(value).ToByteArray();
    }

    public static TurnUsage DeserializeTurnUsage(ReadOnlySpan<byte> payload) =>
        FromTurnUsageProto(TurnUsageProto.Parser.ParseFrom(payload));

    public static byte[] SerializePendingInteraction(PendingInteraction value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return ToPendingInteractionProto(value).ToByteArray();
    }

    public static PendingInteraction DeserializePendingInteraction(ReadOnlySpan<byte> payload) =>
        FromPendingInteractionProto(PendingInteractionProto.Parser.ParseFrom(payload));

    public static byte[] SerializeInteractionResolution(InteractionResolution value)
    {
        ArgumentNullException.ThrowIfNull(value);

        InteractionResolutionProto proto = new()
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

        return proto.ToByteArray();
    }

    public static InteractionResolution DeserializeInteractionResolution(ReadOnlySpan<byte> payload)
    {
        InteractionResolutionProto proto = InteractionResolutionProto.Parser.ParseFrom(payload);
        return new InteractionResolution
        {
            InteractionId = proto.InteractionId,
            Outcome = proto.Outcome,
            OptionId = proto.HasOptionId ? proto.OptionId : null,
            ResolvedBy = proto.HasResolvedBy ? proto.ResolvedBy : null,
            FeedbackJson = proto.HasFeedbackJson ? proto.FeedbackJson : null,
        };
    }

    public static byte[] SerializeWorkerNodeInfo(WorkerNodeInfo value)
    {
        ArgumentNullException.ThrowIfNull(value);

        WorkerNodeInfoProto proto = new()
        {
            WorkerId = value.WorkerId.Value,
            MaxConcurrency = value.MaxConcurrency,
            ActiveSlots = value.ActiveSlots,
            LastHeartbeatUtc = ToTimestamp(value.LastHeartbeatUtc),
        };

        for (int i = 0; i < value.SupportedProviders.Count; i++)
        {
            proto.SupportedProviders.Add(value.SupportedProviders[i].Value);
        }

        proto.PlacementTags.AddRange(value.PlacementTags);
        proto.HostCapabilities.AddRange(value.HostCapabilities);
        return proto.ToByteArray();
    }

    public static WorkerNodeInfo DeserializeWorkerNodeInfo(ReadOnlySpan<byte> payload)
    {
        WorkerNodeInfoProto proto = WorkerNodeInfoProto.Parser.ParseFrom(payload);
        AgentProviderId[] providers = proto.SupportedProviders.Count == 0
            ? []
            : new AgentProviderId[proto.SupportedProviders.Count];

        for (int i = 0; i < proto.SupportedProviders.Count; i++)
        {
            providers[i] = new AgentProviderId(proto.SupportedProviders[i]);
        }

        return new WorkerNodeInfo
        {
            WorkerId = new WorkerId(proto.WorkerId),
            SupportedProviders = providers,
            PlacementTags = [.. proto.PlacementTags],
            HostCapabilities = [.. proto.HostCapabilities],
            MaxConcurrency = proto.MaxConcurrency,
            ActiveSlots = proto.ActiveSlots,
            LastHeartbeatUtc = FromTimestamp(proto.LastHeartbeatUtc),
        };
    }

    private static void AssignEventPayload(AgentEvent value, AgentEventEnvelopeProto envelope)
    {
        switch (value)
        {
            case SessionStateChangedEvent stateChanged:
                envelope.SessionStateChanged = ToStateChangedProto(stateChanged);
                break;
            case TurnEvent turn:
                envelope.Turn = ToTurnProto(turn);
                break;
            case TranscriptItemEvent item:
                envelope.TranscriptItem = ToTranscriptItemProto(item);
                break;
            case ContentDeltaEvent delta:
                envelope.ContentDelta = new ContentDeltaPayloadProto
                {
                    ItemId = delta.ItemId,
                    ByteOffset = delta.ByteOffset,
                    DeltaText = delta.DeltaText,
                };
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
            State = ToSessionStateProto(value.State),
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
            proto.WakeAtUtc = ToTimestamp(wakeAtUtc);
        }

        return proto;
    }

    private static TurnPayloadProto ToTurnProto(TurnEvent value)
    {
        TurnPayloadProto proto = new()
        {
            TurnId = value.TurnId,
            IsCompleted = value.IsCompleted,
            Outcome = ToTurnOutcomeProto(value.Outcome),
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
            proto.QuotaResetAtUtc = ToTimestamp(quotaResetAtUtc);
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

        AppendInteractionOptions(value.Options, proto.Options);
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
            proto.EstimatedCostUsd = FormatDecimal(cost);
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
            proto.ResetsAtUtc = ToTimestamp(resetsAtUtc);
        }

        return proto;
    }

    private static AgentProcessPayloadProto ToAgentProcessProto(AgentProcessEvent value)
    {
        AgentProcessPayloadProto proto = new()
        {
            Phase = value.Phase,
            ExitReason = ToProcessExitReasonProto(value.ExitReason),
        };

        if (value.ProcessId is { } processId)
        {
            proto.ProcessId = processId;
        }

        if (value.ProcessIdentity is { } identity)
        {
            proto.ProcessIdentity = ToProcessIdentityProto(identity);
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

    private static SessionStateChangedEvent FromStateChanged(AgentEventEnvelopeProto env, SessionStateChangedPayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            State = FromSessionStateProto(payload.State),
            Detail = payload.HasDetail ? payload.Detail : null,
            SleepReason = payload.HasSleepReason ? payload.SleepReason : null,
            WakeAtUtc = FromOptionalTimestamp(payload.WakeAtUtc),
        };

    private static TurnEvent FromTurn(AgentEventEnvelopeProto env, TurnPayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            TurnId = payload.TurnId,
            IsCompleted = payload.IsCompleted,
            PromptKey = payload.HasPromptKey ? payload.PromptKey : null,
            Outcome = FromTurnOutcomeProto(payload.Outcome),
            StopReason = payload.HasStopReason ? payload.StopReason : null,
            DurationMs = payload.DurationMs,
            QuotaResetAtUtc = FromOptionalTimestamp(payload.QuotaResetAtUtc),
            StructuredOutputJson = payload.HasStructuredOutputJson ? payload.StructuredOutputJson : null,
        };

    private static TranscriptItemEvent FromTranscriptItem(AgentEventEnvelopeProto env, TranscriptItemPayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            ItemId = payload.ItemId,
            Kind = payload.Kind,
            IsCompleted = payload.IsCompleted,
            Text = payload.HasText ? payload.Text : null,
            ToolName = payload.HasToolName ? payload.ToolName : null,
            ToolInputJson = payload.HasToolInputJson ? payload.ToolInputJson : null,
            IsError = payload.IsError,
            ToolCallId = payload.HasToolCallId ? payload.ToolCallId : null,
        };

    private static ContentDeltaEvent FromContentDelta(AgentEventEnvelopeProto env, ContentDeltaPayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            ItemId = payload.ItemId,
            ByteOffset = payload.ByteOffset,
            DeltaText = payload.DeltaText,
        };

    private static InteractionRequestedEvent FromInteractionRequested(AgentEventEnvelopeProto env, InteractionRequestedPayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            InteractionId = payload.InteractionId,
            Kind = payload.Kind,
            Title = payload.Title,
            PayloadJson = payload.HasPayloadJson ? payload.PayloadJson : null,
            Options = FromInteractionOptions(payload.Options),
        };

    private static InteractionResolvedEvent FromInteractionResolved(AgentEventEnvelopeProto env, InteractionResolvedPayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            InteractionId = payload.InteractionId,
            Outcome = payload.Outcome,
            OptionId = payload.HasOptionId ? payload.OptionId : null,
            ResolvedBy = payload.HasResolvedBy ? payload.ResolvedBy : null,
            FeedbackJson = payload.HasFeedbackJson ? payload.FeedbackJson : null,
        };

    private static SendAdmittedEvent FromSendAdmitted(AgentEventEnvelopeProto env, SendAdmittedPayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            SendKey = payload.SendKey,
            Verb = payload.Verb,
            Text = payload.HasText ? payload.Text : null,
            SenderId = payload.HasSenderId ? payload.SenderId : null,
            HopCount = payload.HopCount,
        };

    private static UsageObservedEvent FromUsageObserved(AgentEventEnvelopeProto env, UsageObservedPayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            TurnId = payload.TurnId,
            Model = payload.Model,
            InputTokens = payload.InputTokens,
            OutputTokens = payload.OutputTokens,
            CacheReadTokens = payload.CacheReadTokens,
            CacheWrite5mTokens = payload.CacheWrite5MTokens,
            CacheWrite1hTokens = payload.CacheWrite1HTokens,
            ContextWindowTokens = payload.ContextWindowTokens,
            EstimatedCostUsd = payload.HasEstimatedCostUsd
                ? ParseRequiredDecimal(payload.EstimatedCostUsd, nameof(UsageObservedEvent.EstimatedCostUsd))
                : null,
            IsTurnTotal = payload.IsTurnTotal,
        };

    private static QuotaObservedEvent FromQuotaObserved(AgentEventEnvelopeProto env, QuotaObservedPayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            Provider = new AgentProviderId(payload.Provider),
            AccountId = new AccountId(payload.AccountId),
            Status = payload.Status,
            LimitingWindow = payload.HasLimitingWindow ? payload.LimitingWindow : null,
            Utilization = payload.HasUtilization ? payload.Utilization : null,
            ResetsAtUtc = FromOptionalTimestamp(payload.ResetsAtUtc),
        };

    private static AgentProcessEvent FromAgentProcess(AgentEventEnvelopeProto env, AgentProcessPayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            Phase = payload.Phase,
            ProcessId = payload.HasProcessId ? payload.ProcessId : null,
            ProcessIdentity = payload.ProcessIdentity is null ? null : FromProcessIdentityProto(payload.ProcessIdentity),
            VendorSessionId = payload.HasVendorSessionId ? payload.VendorSessionId : null,
            AgentVersion = payload.HasAgentVersion ? payload.AgentVersion : null,
            ExitReason = FromProcessExitReasonProto(payload.ExitReason),
            ExitCode = payload.HasExitCode ? payload.ExitCode : null,
        };

    private static NoticeEvent FromNotice(AgentEventEnvelopeProto env, NoticePayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            Level = payload.Level,
            Code = payload.Code,
            Message = payload.Message,
            DataJson = payload.HasDataJson ? payload.DataJson : null,
        };

    private static FlowControlEvent FromFlowControl(AgentEventEnvelopeProto env, FlowControlPayloadProto payload) =>
        new()
        {
            SessionId = new SessionId(env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = env.EventId,
            Kind = payload.Kind,
            HeadSequence = payload.HeadSequence,
            Detail = payload.HasDetail ? payload.Detail : null,
        };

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

    private static UnknownAgentEvent FromUnknownEvent(AgentEventEnvelopeProto env, UnknownEventPayloadProto payload)
    {
        RecordUnknownEvent(payload.RawDiscriminator);
        return new UnknownAgentEvent
        {
            SessionId = new SessionId(string.IsNullOrWhiteSpace(env.SessionId) ? "unknown" : env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = string.IsNullOrWhiteSpace(env.JournalEpoch) ? "unknown" : env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = string.IsNullOrWhiteSpace(env.EventId) ? "unknown" : env.EventId,
            RawDiscriminator = payload.RawDiscriminator,
            RawPayloadJson = payload.HasRawPayloadJson ? payload.RawPayloadJson : null,
        };
    }

    private static UnknownAgentEvent FromUnrecognizedEnvelope(AgentEventEnvelopeProto env, ReadOnlySpan<byte> payload)
    {
        int? unknownFieldNumber = FindFirstUnknownFieldNumber(payload, maxKnownFieldNumber: 22);
        string discriminator = unknownFieldNumber is { } fieldNumber
            ? $"protobuf:field_{fieldNumber}"
            : env.PayloadCase == AgentEventEnvelopeProto.PayloadOneofCase.None
                ? "protobuf:payload_none"
                : $"protobuf:{env.PayloadCase}";

        RecordUnknownEvent(discriminator);
        string rawPayloadJson = $"{{\"encoding\":\"base64\",\"payload\":\"{Convert.ToBase64String(payload)}\"}}";

        return new UnknownAgentEvent
        {
            SessionId = new SessionId(string.IsNullOrWhiteSpace(env.SessionId) ? "unknown" : env.SessionId),
            Sequence = env.Sequence,
            JournalEpoch = string.IsNullOrWhiteSpace(env.JournalEpoch) ? "unknown" : env.JournalEpoch,
            WorkerEpoch = env.WorkerEpoch,
            AgentEpoch = env.AgentEpoch,
            SourceLine = env.SourceLine,
            SourceTimestampUtc = FromTimestamp(env.SourceTimestampUtc),
            PublishedAtUtc = FromTimestamp(env.PublishedAtUtc),
            EventId = string.IsNullOrWhiteSpace(env.EventId) ? "unknown" : env.EventId,
            RawDiscriminator = discriminator,
            RawPayloadJson = rawPayloadJson,
        };
    }

    internal static int? FindFirstUnknownFieldNumber(ReadOnlySpan<byte> payload, int maxKnownFieldNumber)
    {
        CodedInputStream input = new(payload.ToArray());
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            int fieldNumber = WireFormat.GetTagFieldNumber(tag);
            if (fieldNumber > maxKnownFieldNumber)
            {
                return fieldNumber;
            }

            input.SkipLastField();
        }

        return null;
    }

    internal static void RecordUnknownEvent(string discriminator) =>
        AgentSdkDiagnostics.UnknownEvents.Add(
            1,
            new KeyValuePair<string, object?>("wire.format", "protobuf"),
            new KeyValuePair<string, object?>("wire.discriminator", discriminator));

    private static SessionSnapshotProto CreateSnapshotProtoBase(SessionSnapshot value) =>
        new()
        {
            SessionId = value.SessionId.Value,
            Provider = value.Provider.Value,
            State = ToSessionStateProto(value.State),
            LastSequence = value.LastSequence,
            JournalEpoch = value.JournalEpoch,
            WorkerEpoch = value.WorkerEpoch,
            AgentEpoch = value.AgentEpoch,
            CompletedTurns = value.CompletedTurns,
            TotalInputTokens = value.TotalInputTokens,
            TotalOutputTokens = value.TotalOutputTokens,
            TotalCacheReadTokens = value.TotalCacheReadTokens,
            TotalCacheWriteTokens = value.TotalCacheWriteTokens,
            TotalSpentUsd = FormatDecimal(value.TotalSpentUsd),
            LastCacheReadRatio = value.LastCacheReadRatio,
            UpdatedAtUtc = ToTimestamp(value.UpdatedAtUtc),
            Depth = value.Depth,
            LastProcessedSourceLine = value.LastProcessedSourceLine,
            ConsecutiveProcessFailures = value.ConsecutiveProcessFailures,
        };

    private static void PopulateSnapshotOptionals(SessionSnapshot value, SessionSnapshotProto proto)
    {
        if (value.RunId is { } runId)
        {
            proto.RunId = runId.Value;
        }

        if (value.AgentSlug is not null)
        {
            proto.AgentSlug = value.AgentSlug;
        }

        if (value.AccountId is { } accountId)
        {
            proto.AccountId = accountId.Value;
        }

        if (value.VendorSessionId is not null)
        {
            proto.VendorSessionId = value.VendorSessionId;
        }

        if (value.ActiveTurnId is not null)
        {
            proto.ActiveTurnId = value.ActiveTurnId;
        }

        if (value.SleepReason is not null)
        {
            proto.SleepReason = value.SleepReason;
        }

        if (value.WakeAtUtc is { } wakeAtUtc)
        {
            proto.WakeAtUtc = ToTimestamp(wakeAtUtc);
        }

        if (value.LastDetail is not null)
        {
            proto.LastDetail = value.LastDetail;
        }

        if (value.ParentSessionId is { } parentSessionId)
        {
            proto.ParentSessionId = parentSessionId.Value;
        }

        if (value.ActiveProcess is { } activeProcess)
        {
            proto.ActiveProcess = ToProcessIdentityProto(activeProcess);
        }
    }

    private static Dictionary<string, PendingInteraction> FromPendingInteractionsMap(
        Google.Protobuf.Collections.MapField<string, PendingInteractionProto> source)
    {
        Dictionary<string, PendingInteraction> result = new(source.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, PendingInteractionProto> entry in source)
        {
            result.Add(entry.Key, FromPendingInteractionProto(entry.Value));
        }

        return result;
    }

    private static HashSet<string> FromAdmittedSendKeys(Google.Protobuf.Collections.RepeatedField<string> source)
    {
        HashSet<string> result = new(source.Count, StringComparer.Ordinal);
        for (int i = 0; i < source.Count; i++)
        {
            result.Add(source[i]);
        }

        return result;
    }

    private static SessionSummaryProto ToSummaryProto(SessionSummary value)
    {
        SessionSummaryProto proto = new()
        {
            SessionId = value.SessionId.Value,
            Provider = value.Provider.Value,
            State = ToSessionStateProto(value.State),
            CompletedTurns = value.CompletedTurns,
            LastSequence = value.LastSequence,
            TotalSpentUsd = FormatDecimal(value.TotalSpentUsd),
            UpdatedAtUtc = ToTimestamp(value.UpdatedAtUtc),
        };

        if (value.AgentSlug is not null)
        {
            proto.AgentSlug = value.AgentSlug;
        }

        return proto;
    }

    private static SessionSummary FromSummaryProto(SessionSummaryProto proto) =>
        new()
        {
            SessionId = new SessionId(proto.SessionId),
            Provider = new AgentProviderId(proto.Provider),
            AgentSlug = proto.HasAgentSlug ? proto.AgentSlug : null,
            State = FromSessionStateProto(proto.State),
            CompletedTurns = proto.CompletedTurns,
            LastSequence = proto.LastSequence,
            TotalSpentUsd = ParseRequiredDecimalOrDefault(proto.TotalSpentUsd, nameof(SessionSummary.TotalSpentUsd)),
            UpdatedAtUtc = FromTimestamp(proto.UpdatedAtUtc),
        };

    private static TurnUsageProto ToTurnUsageProto(TurnUsage value)
    {
        TurnUsageProto proto = new()
        {
            InputTokens = value.InputTokens,
            OutputTokens = value.OutputTokens,
            CacheReadTokens = value.CacheReadTokens,
            CacheWriteTokens = value.CacheWriteTokens,
        };

        if (value.EstimatedCostUsd is { } cost)
        {
            proto.HasEstimatedCostUsd = true;
            proto.EstimatedCostUsd = FormatDecimal(cost);
        }

        return proto;
    }

    private static TurnUsage FromTurnUsageProto(TurnUsageProto proto) =>
        new()
        {
            InputTokens = proto.InputTokens,
            OutputTokens = proto.OutputTokens,
            CacheReadTokens = proto.CacheReadTokens,
            CacheWriteTokens = proto.CacheWriteTokens,
            EstimatedCostUsd = proto.HasEstimatedCostUsd
                ? ParseRequiredDecimal(proto.EstimatedCostUsd, nameof(TurnUsage.EstimatedCostUsd))
                : null,
        };

    private static PendingInteractionProto ToPendingInteractionProto(PendingInteraction value)
    {
        PendingInteractionProto proto = new()
        {
            InteractionId = value.InteractionId,
            Kind = value.Kind,
            Title = value.Title,
            RequestedAtUtc = ToTimestamp(value.RequestedAtUtc),
        };

        if (value.PayloadJson is not null)
        {
            proto.PayloadJson = value.PayloadJson;
        }

        AppendInteractionOptions(value.Options, proto.Options);
        return proto;
    }

    private static PendingInteraction FromPendingInteractionProto(PendingInteractionProto proto) =>
        new(
            proto.InteractionId,
            proto.Kind,
            proto.Title,
            proto.HasPayloadJson ? proto.PayloadJson : null,
            FromInteractionOptions(proto.Options),
            FromTimestamp(proto.RequestedAtUtc));

    private static void AppendInteractionOptions(
        IReadOnlyList<InteractionOption> options,
        Google.Protobuf.Collections.RepeatedField<InteractionOptionProto> target)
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

    private static InteractionOption[] FromInteractionOptions(
        Google.Protobuf.Collections.RepeatedField<InteractionOptionProto> options)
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

    private static ProcessIdentityProto ToProcessIdentityProto(ProcessIdentity value)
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

    private static ProcessIdentity FromProcessIdentityProto(ProcessIdentityProto proto) =>
        new(
            proto.ProcessId,
            proto.StartTimeUtcTicks,
            proto.HasHolderProcessId ? proto.HolderProcessId : null);

    private static TimestampOffsetProto ToTimestamp(DateTimeOffset value) =>
        new()
        {
            UtcTicks = value.UtcTicks,
            OffsetMinutes = (int)value.Offset.TotalMinutes,
        };

    private static DateTimeOffset FromTimestamp(TimestampOffsetProto? proto) =>
        proto is null
            ? default
            : new DateTimeOffset(proto.UtcTicks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(proto.OffsetMinutes));

    private static DateTimeOffset? FromOptionalTimestamp(TimestampOffsetProto? proto) =>
        proto is null ? null : FromTimestamp(proto);

    private static string FormatDecimal(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private static decimal ParseRequiredDecimal(string raw, string fieldName)
    {
        if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed))
        {
            return parsed;
        }

        throw new InvalidDataException($"Invalid decimal value '{raw}' for field '{fieldName}'.");
    }

    private static decimal ParseRequiredDecimalOrDefault(string raw, string fieldName) =>
        string.IsNullOrEmpty(raw) ? 0m : ParseRequiredDecimal(raw, fieldName);

    private static SessionStateProto ToSessionStateProto(SessionState value) => value switch
    {
        SessionState.Unspecified => SessionStateProto.Unspecified,
        SessionState.Starting => SessionStateProto.Starting,
        SessionState.WarmIdle => SessionStateProto.WarmIdle,
        SessionState.RunningTurn => SessionStateProto.RunningTurn,
        SessionState.WaitingExternal => SessionStateProto.WaitingExternal,
        SessionState.AsleepIdle => SessionStateProto.AsleepIdle,
        SessionState.Closed => SessionStateProto.Closed,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported SessionState value."),
    };

    private static SessionState FromSessionStateProto(SessionStateProto value)
    {
        switch (value)
        {
            case SessionStateProto.Unspecified:
                return SessionState.Unspecified;
            case SessionStateProto.Starting:
                return SessionState.Starting;
            case SessionStateProto.WarmIdle:
                return SessionState.WarmIdle;
            case SessionStateProto.RunningTurn:
                return SessionState.RunningTurn;
            case SessionStateProto.WaitingExternal:
                return SessionState.WaitingExternal;
            case SessionStateProto.AsleepIdle:
                return SessionState.AsleepIdle;
            case SessionStateProto.Closed:
                return SessionState.Closed;
            default:
                RecordUnknownEvent($"enum:SessionStateProto:{(int)value}");
                return SessionState.Unspecified;
        }
    }

    private static TurnOutcomeProto ToTurnOutcomeProto(TurnOutcome value) => value switch
    {
        TurnOutcome.Unspecified => TurnOutcomeProto.Unspecified,
        TurnOutcome.Success => TurnOutcomeProto.Success,
        TurnOutcome.Error => TurnOutcomeProto.Error,
        TurnOutcome.Interrupted => TurnOutcomeProto.Interrupted,
        TurnOutcome.QuotaLimit => TurnOutcomeProto.QuotaLimit,
        TurnOutcome.MaxTurns => TurnOutcomeProto.MaxTurns,
        TurnOutcome.BudgetExceeded => TurnOutcomeProto.BudgetExceeded,
        TurnOutcome.Yielded => TurnOutcomeProto.Yielded,
        TurnOutcome.ProcessExit => TurnOutcomeProto.ProcessExit,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported TurnOutcome value."),
    };

    private static TurnOutcome FromTurnOutcomeProto(TurnOutcomeProto value)
    {
        switch (value)
        {
            case TurnOutcomeProto.Unspecified:
                return TurnOutcome.Unspecified;
            case TurnOutcomeProto.Success:
                return TurnOutcome.Success;
            case TurnOutcomeProto.Error:
                return TurnOutcome.Error;
            case TurnOutcomeProto.Interrupted:
                return TurnOutcome.Interrupted;
            case TurnOutcomeProto.QuotaLimit:
                return TurnOutcome.QuotaLimit;
            case TurnOutcomeProto.MaxTurns:
                return TurnOutcome.MaxTurns;
            case TurnOutcomeProto.BudgetExceeded:
                return TurnOutcome.BudgetExceeded;
            case TurnOutcomeProto.Yielded:
                return TurnOutcome.Yielded;
            case TurnOutcomeProto.ProcessExit:
                return TurnOutcome.ProcessExit;
            default:
                RecordUnknownEvent($"enum:TurnOutcomeProto:{(int)value}");
                return TurnOutcome.Unspecified;
        }
    }

    private static ProcessExitReasonProto ToProcessExitReasonProto(ProcessExitReason value) => value switch
    {
        ProcessExitReason.Normal => ProcessExitReasonProto.Normal,
        ProcessExitReason.NonZeroExit => ProcessExitReasonProto.NonZeroExit,
        ProcessExitReason.Signaled => ProcessExitReasonProto.Signaled,
        ProcessExitReason.Timeout => ProcessExitReasonProto.Timeout,
        ProcessExitReason.Crash => ProcessExitReasonProto.Crash,
        ProcessExitReason.Oom => ProcessExitReasonProto.Oom,
        ProcessExitReason.WatchdogKilled => ProcessExitReasonProto.WatchdogKilled,
        ProcessExitReason.LeaseExpired => ProcessExitReasonProto.LeaseExpired,
        ProcessExitReason.HolderLost => ProcessExitReasonProto.HolderLost,
        ProcessExitReason.MemoryLimitExceeded => ProcessExitReasonProto.MemoryLimitExceeded,
        ProcessExitReason.OutputLimitExceeded => ProcessExitReasonProto.OutputLimitExceeded,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unsupported ProcessExitReason value."),
    };

    private static ProcessExitReason FromProcessExitReasonProto(ProcessExitReasonProto value)
    {
        switch (value)
        {
            case ProcessExitReasonProto.Normal:
                return ProcessExitReason.Normal;
            case ProcessExitReasonProto.NonZeroExit:
                return ProcessExitReason.NonZeroExit;
            case ProcessExitReasonProto.Signaled:
                return ProcessExitReason.Signaled;
            case ProcessExitReasonProto.Timeout:
                return ProcessExitReason.Timeout;
            case ProcessExitReasonProto.Crash:
                return ProcessExitReason.Crash;
            case ProcessExitReasonProto.Oom:
                return ProcessExitReason.Oom;
            case ProcessExitReasonProto.WatchdogKilled:
                return ProcessExitReason.WatchdogKilled;
            case ProcessExitReasonProto.LeaseExpired:
                return ProcessExitReason.LeaseExpired;
            case ProcessExitReasonProto.HolderLost:
                return ProcessExitReason.HolderLost;
            case ProcessExitReasonProto.MemoryLimitExceeded:
                return ProcessExitReason.MemoryLimitExceeded;
            case ProcessExitReasonProto.OutputLimitExceeded:
                return ProcessExitReason.OutputLimitExceeded;
            default:
                RecordUnknownEvent($"enum:ProcessExitReasonProto:{(int)value}");
                return ProcessExitReason.Normal;
        }
    }
}
