using System.Buffers;
using System.Collections.Frozen;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Serialization.Protobuf.Generated.Session.V1;
using Google.Protobuf;
using Google.Protobuf.Collections;

namespace AgentSdk.Serialization.Protobuf.Mappers;

internal static class SessionModelProtoMapper
{
    public static byte[] SerializeSnapshot(SessionSnapshot value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return BuildSnapshotProto(value).ToByteArray();
    }

    public static void SerializeSnapshot(SessionSnapshot value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);
        BuildSnapshotProto(value).WriteTo(writer);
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
            State = ProtoPrimitives.FromSessionStateProto(proto.State),
            LastSequence = proto.LastSequence,
            JournalEpoch = proto.JournalEpoch,
            WorkerEpoch = proto.WorkerEpoch,
            AgentEpoch = proto.AgentEpoch,
            VendorSessionId = proto.HasVendorSessionId ? proto.VendorSessionId : null,
            ActiveTurnId = proto.HasActiveTurnId ? proto.ActiveTurnId : null,
            CompletedTurns = proto.CompletedTurns,
            CompletedAutonomousTurns = proto.CompletedAutonomousTurns,
            TotalInputTokens = proto.TotalInputTokens,
            TotalOutputTokens = proto.TotalOutputTokens,
            TotalCacheReadTokens = proto.TotalCacheReadTokens,
            TotalCacheWriteTokens = proto.TotalCacheWriteTokens,
            TotalCacheWrite5mTokens = proto.TotalCacheWrite5MTokens,
            TotalCacheWrite1hTokens = proto.TotalCacheWrite1HTokens,
            TotalSpentUsd = ProtoPrimitives.ParseRequiredDecimalOrDefault(proto.TotalSpentUsd, nameof(SessionSnapshot.TotalSpentUsd)),
            LastCumulativeProcessCostUsd = proto.HasLastCumulativeProcessCostUsd
                ? ProtoPrimitives.ParseRequiredDecimal(proto.LastCumulativeProcessCostUsd, nameof(SessionSnapshot.LastCumulativeProcessCostUsd))
                : null,
            UnknownEventCount = proto.UnknownEventCount,
            LastCacheReadRatio = proto.LastCacheReadRatio,
            SleepReason = proto.HasSleepReason ? proto.SleepReason : null,
            WakeAtUtc = ProtoPrimitives.FromOptionalTimestamp(proto.WakeAtUtc),
            PendingInteractions = FromPendingInteractionsMap(proto.PendingInteractions),
            ActiveBackgroundTasks = FromActiveBackgroundTasksMap(proto.ActiveBackgroundTasks),
            AdmittedSendKeys = FromAdmittedSendKeys(proto.AdmittedSendKeys),
            LastDetail = proto.HasLastDetail ? proto.LastDetail : null,
            UpdatedAtUtc = ProtoPrimitives.FromTimestamp(proto.UpdatedAtUtc),
            ParentSessionId = proto.HasParentSessionId ? new SessionId(proto.ParentSessionId) : null,
            Depth = proto.Depth,
            ActiveProcess = proto.ActiveProcess is null ? null : ProtoPrimitives.FromProcessIdentityProto(proto.ActiveProcess),
            LastProcessedSourceLine = proto.LastProcessedSourceLine,
            ConsecutiveProcessFailures = proto.ConsecutiveProcessFailures,
        };
    }

    public static byte[] SerializeSummary(SessionSummary value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return ToSummaryProto(value).ToByteArray();
    }

    public static void SerializeSummary(SessionSummary value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);
        ToSummaryProto(value).WriteTo(writer);
    }

    public static SessionSummary DeserializeSummary(ReadOnlySpan<byte> payload) =>
        FromSummaryProto(SessionSummaryProto.Parser.ParseFrom(payload));

    public static byte[] SerializeSummaryList(IReadOnlyList<SessionSummary> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return BuildSummaryListProto(value).ToByteArray();
    }

    public static void SerializeSummaryList(IReadOnlyList<SessionSummary> value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);
        BuildSummaryListProto(value).WriteTo(writer);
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
        return BuildFilterProto(value).ToByteArray();
    }

    public static void SerializeFilter(SessionFilter value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);
        BuildFilterProto(value).WriteTo(writer);
    }

    public static SessionFilter DeserializeFilter(ReadOnlySpan<byte> payload)
    {
        SessionFilterProto proto = SessionFilterProto.Parser.ParseFrom(payload);
        return new SessionFilter
        {
            Provider = proto.HasProvider ? new AgentProviderId(proto.Provider) : null,
            AgentSlug = proto.HasAgentSlug ? proto.AgentSlug : null,
            State = proto.HasState ? ProtoPrimitives.FromSessionStateProto(proto.State) : null,
            RunId = proto.HasRunId ? new RunId(proto.RunId) : null,
        };
    }

    public static byte[] SerializeTurnResult(TurnResult value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return BuildTurnResultProto(value).ToByteArray();
    }

    public static void SerializeTurnResult(TurnResult value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);
        BuildTurnResultProto(value).WriteTo(writer);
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
            Outcome = ProtoPrimitives.FromTurnOutcomeProto(proto.Outcome),
            ResponseText = proto.ResponseText,
            StructuredOutputJson = proto.HasStructuredOutputJson ? proto.StructuredOutputJson : null,
            DurationMs = proto.DurationMs,
            Usage = proto.Usage is null ? new TurnUsage() : FromTurnUsageProto(proto.Usage),
            PendingInteractions = interactions,
            StopReason = proto.HasStopReason ? proto.StopReason : null,
            Errors = proto.Errors.Count == 0 ? [] : [.. proto.Errors],
            NumTurns = proto.HasNumTurns ? proto.NumTurns : null,
            DurationApiMs = proto.HasDurationApiMs ? proto.DurationApiMs : null,
            Diagnostics = proto.Diagnostics is null ? null : ProtoPrimitives.FromTurnDiagnosticsProto(proto.Diagnostics),
            Model = proto.HasModel ? proto.Model : null,
            Origin = ProtoPrimitives.FromTurnOriginProto(proto.Origin),
        };
    }

    public static byte[] SerializeTurnUsage(TurnUsage value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return ToTurnUsageProto(value).ToByteArray();
    }

    public static void SerializeTurnUsage(TurnUsage value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);
        ToTurnUsageProto(value).WriteTo(writer);
    }

    public static TurnUsage DeserializeTurnUsage(ReadOnlySpan<byte> payload) =>
        FromTurnUsageProto(TurnUsageProto.Parser.ParseFrom(payload));

    public static byte[] SerializePendingInteraction(PendingInteraction value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return ToPendingInteractionProto(value).ToByteArray();
    }

    public static void SerializePendingInteraction(PendingInteraction value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);
        ToPendingInteractionProto(value).WriteTo(writer);
    }

    public static PendingInteraction DeserializePendingInteraction(ReadOnlySpan<byte> payload) =>
        FromPendingInteractionProto(PendingInteractionProto.Parser.ParseFrom(payload));

    public static byte[] SerializeInteractionResolution(InteractionResolution value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return BuildInteractionResolutionProto(value).ToByteArray();
    }

    public static void SerializeInteractionResolution(InteractionResolution value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);
        BuildInteractionResolutionProto(value).WriteTo(writer);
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
        return BuildWorkerNodeInfoProto(value).ToByteArray();
    }

    public static void SerializeWorkerNodeInfo(WorkerNodeInfo value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(writer);
        BuildWorkerNodeInfoProto(value).WriteTo(writer);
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
            LastHeartbeatUtc = ProtoPrimitives.FromTimestamp(proto.LastHeartbeatUtc),
        };
    }

    private static SessionSnapshotProto BuildSnapshotProto(SessionSnapshot value)
    {
        SessionSnapshotProto proto = CreateSnapshotProtoBase(value);
        PopulateSnapshotOptionals(value, proto);

        foreach (KeyValuePair<string, PendingInteraction> entry in value.PendingInteractions)
        {
            proto.PendingInteractions.Add(entry.Key, ToPendingInteractionProto(entry.Value));
        }

        foreach (KeyValuePair<string, BackgroundTaskInfo> entry in value.ActiveBackgroundTasks)
        {
            proto.ActiveBackgroundTasks.Add(entry.Key, ProtoPrimitives.ToBackgroundTaskInfoProto(entry.Value));
        }

        proto.AdmittedSendKeys.AddRange(value.AdmittedSendKeys);
        return proto;
    }

    private static SessionSummaryListProto BuildSummaryListProto(IReadOnlyList<SessionSummary> value)
    {
        SessionSummaryListProto proto = new();
        for (int i = 0; i < value.Count; i++)
        {
            proto.Items.Add(ToSummaryProto(value[i]));
        }

        return proto;
    }

    private static SessionFilterProto BuildFilterProto(SessionFilter value)
    {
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
            proto.State = ProtoPrimitives.ToSessionStateProto(state);
        }

        if (value.RunId is { } runId)
        {
            proto.RunId = runId.Value;
        }

        return proto;
    }

    private static TurnResultProto BuildTurnResultProto(TurnResult value)
    {
        TurnResultProto proto = new()
        {
            SessionId = value.SessionId.Value,
            TurnId = value.TurnId,
            SendKey = value.SendKey,
            Outcome = ProtoPrimitives.ToTurnOutcomeProto(value.Outcome),
            ResponseText = value.ResponseText,
            DurationMs = value.DurationMs,
            Usage = ToTurnUsageProto(value.Usage),
            Origin = ProtoPrimitives.ToTurnOriginProto(value.Origin),
        };

        if (value.StructuredOutputJson is not null)
        {
            proto.StructuredOutputJson = value.StructuredOutputJson;
        }

        if (value.StopReason is not null) proto.StopReason = value.StopReason;
        if (value.Errors.Count > 0) proto.Errors.AddRange(value.Errors);
        if (value.NumTurns is { } numTurns) proto.NumTurns = numTurns;
        if (value.DurationApiMs is { } durationApiMs) proto.DurationApiMs = durationApiMs;
        if (value.Diagnostics is { } diagnostics) proto.Diagnostics = ProtoPrimitives.ToTurnDiagnosticsProto(diagnostics);
        if (value.Model is not null) proto.Model = value.Model;

        for (int i = 0; i < value.PendingInteractions.Count; i++)
        {
            proto.PendingInteractions.Add(ToPendingInteractionProto(value.PendingInteractions[i]));
        }

        return proto;
    }

    private static InteractionResolutionProto BuildInteractionResolutionProto(InteractionResolution value)
    {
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

        return proto;
    }

    private static WorkerNodeInfoProto BuildWorkerNodeInfoProto(WorkerNodeInfo value)
    {
        WorkerNodeInfoProto proto = new()
        {
            WorkerId = value.WorkerId.Value,
            MaxConcurrency = value.MaxConcurrency,
            ActiveSlots = value.ActiveSlots,
            LastHeartbeatUtc = ProtoPrimitives.ToTimestamp(value.LastHeartbeatUtc),
        };

        for (int i = 0; i < value.SupportedProviders.Count; i++)
        {
            proto.SupportedProviders.Add(value.SupportedProviders[i].Value);
        }

        proto.PlacementTags.AddRange(value.PlacementTags);
        proto.HostCapabilities.AddRange(value.HostCapabilities);
        return proto;
    }

    private static SessionSnapshotProto CreateSnapshotProtoBase(SessionSnapshot value) =>
        new()
        {
            SessionId = value.SessionId.Value,
            Provider = value.Provider.Value,
            State = ProtoPrimitives.ToSessionStateProto(value.State),
            LastSequence = value.LastSequence,
            JournalEpoch = value.JournalEpoch,
            WorkerEpoch = value.WorkerEpoch,
            AgentEpoch = value.AgentEpoch,
            CompletedTurns = value.CompletedTurns,
            CompletedAutonomousTurns = value.CompletedAutonomousTurns,
            TotalInputTokens = value.TotalInputTokens,
            TotalOutputTokens = value.TotalOutputTokens,
            TotalCacheReadTokens = value.TotalCacheReadTokens,
            TotalCacheWriteTokens = value.TotalCacheWriteTokens,
            TotalCacheWrite5MTokens = value.TotalCacheWrite5mTokens,
            TotalCacheWrite1HTokens = value.TotalCacheWrite1hTokens,
            TotalSpentUsd = ProtoPrimitives.FormatDecimal(value.TotalSpentUsd),
            UnknownEventCount = value.UnknownEventCount,
            LastCacheReadRatio = value.LastCacheReadRatio,
            UpdatedAtUtc = ProtoPrimitives.ToTimestamp(value.UpdatedAtUtc),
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
            proto.WakeAtUtc = ProtoPrimitives.ToTimestamp(wakeAtUtc);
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
            proto.ActiveProcess = ProtoPrimitives.ToProcessIdentityProto(activeProcess);
        }

        if (value.LastCumulativeProcessCostUsd is { } lastCost)
        {
            proto.LastCumulativeProcessCostUsd = ProtoPrimitives.FormatDecimal(lastCost);
        }
    }

    private static IReadOnlyDictionary<string, BackgroundTaskInfo> FromActiveBackgroundTasksMap(
        MapField<string, BackgroundTaskInfoProto> source)
    {
        if (source.Count == 0)
        {
            return FrozenDictionary<string, BackgroundTaskInfo>.Empty;
        }

        Dictionary<string, BackgroundTaskInfo> result = new(source.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, BackgroundTaskInfoProto> entry in source)
        {
            result.Add(entry.Key, ProtoPrimitives.FromBackgroundTaskInfoProto(entry.Value));
        }

        return result;
    }

    private static IReadOnlyDictionary<string, PendingInteraction> FromPendingInteractionsMap(
        MapField<string, PendingInteractionProto> source)
    {
        if (source.Count == 0)
        {
            return FrozenDictionary<string, PendingInteraction>.Empty;
        }

        Dictionary<string, PendingInteraction> result = new(source.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, PendingInteractionProto> entry in source)
        {
            result.Add(entry.Key, FromPendingInteractionProto(entry.Value));
        }

        return result;
    }

    private static IReadOnlySet<string> FromAdmittedSendKeys(RepeatedField<string> source)
    {
        if (source.Count == 0)
        {
            return FrozenSet<string>.Empty;
        }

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
            State = ProtoPrimitives.ToSessionStateProto(value.State),
            CompletedTurns = value.CompletedTurns,
            LastSequence = value.LastSequence,
            TotalSpentUsd = ProtoPrimitives.FormatDecimal(value.TotalSpentUsd),
            UpdatedAtUtc = ProtoPrimitives.ToTimestamp(value.UpdatedAtUtc),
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
            State = ProtoPrimitives.FromSessionStateProto(proto.State),
            CompletedTurns = proto.CompletedTurns,
            LastSequence = proto.LastSequence,
            TotalSpentUsd = ProtoPrimitives.ParseRequiredDecimalOrDefault(proto.TotalSpentUsd, nameof(SessionSummary.TotalSpentUsd)),
            UpdatedAtUtc = ProtoPrimitives.FromTimestamp(proto.UpdatedAtUtc),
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
            proto.EstimatedCostUsd = ProtoPrimitives.FormatDecimal(cost);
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
                ? ProtoPrimitives.ParseRequiredDecimal(proto.EstimatedCostUsd, nameof(TurnUsage.EstimatedCostUsd))
                : null,
        };

    private static PendingInteractionProto ToPendingInteractionProto(PendingInteraction value)
    {
        PendingInteractionProto proto = new()
        {
            InteractionId = value.InteractionId,
            Kind = value.Kind,
            Title = value.Title,
            RequestedAtUtc = ProtoPrimitives.ToTimestamp(value.RequestedAtUtc),
        };

        if (value.PayloadJson is not null)
        {
            proto.PayloadJson = value.PayloadJson;
        }

        ProtoPrimitives.AppendInteractionOptions(value.Options, proto.Options);
        return proto;
    }

    private static PendingInteraction FromPendingInteractionProto(PendingInteractionProto proto) =>
        new(
            proto.InteractionId,
            proto.Kind,
            proto.Title,
            proto.HasPayloadJson ? proto.PayloadJson : null,
            ProtoPrimitives.FromInteractionOptions(proto.Options),
            ProtoPrimitives.FromTimestamp(proto.RequestedAtUtc));
}
