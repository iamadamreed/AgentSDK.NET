using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Serialization.Protobuf;
using AgentSdk.Serialization.Protobuf.Effects;
using AgentSdk.WorkQueue;
using Google.Protobuf;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Extensions.Tests;

public sealed class ProtobufWireCompatibilityTests
{
    private const string SessionProtoRelativePath = "src/AgentSdk.Serialization.Protobuf/Protos/agentsdk/session/v1/session.proto";
    private const string EffectProtoRelativePath = "src/AgentSdk.Serialization.Protobuf/Protos/agentsdk/effect/v1/effect.proto";

    private static readonly ProtobufAgentSerializer Serializer = ProtobufAgentSerializer.Default;
    private static readonly SessionId TestSessionId = new("sess-proto-compat-01");
    private static readonly SessionId ParentSessionId = new("sess-proto-parent-00");
    private static readonly RunId TestRunId = new("run-proto-compat-01");
    private static readonly WorkerId TestWorkerId = new("worker-proto-west-1");
    private static readonly AccountId TestAccountId = new("acct-proto-slot-1");
    private static readonly DateTimeOffset NegSixOffset = new DateTimeOffset(2026, 12, 24, 14, 30, 15, 123, TimeSpan.FromHours(-6)).AddTicks(4567);
    private static readonly DateTimeOffset PosFiveThirtyOffset = new DateTimeOffset(2026, 12, 25, 2, 15, 42, 987, TimeSpan.FromMinutes(330)).AddTicks(1234);
    private static readonly DateTimeOffset LaterPosOffset = new DateTimeOffset(2026, 12, 26, 9, 45, 0, 500, TimeSpan.FromHours(2)).AddTicks(89);

    [Test]
    public async Task All_Twelve_AgentEvent_Subtypes_RoundTrip_Losslessly_Base_And_Concrete()
    {
        AgentEvent[] events = CreateAllTwelveEvents();
        await Assert.That(events.Select(static e => e.GetType()).Distinct().Count()).IsEqualTo(12);

        await VerifyEventRoundTripAsync((SessionStateChangedEvent)events[0]).ConfigureAwait(false);
        await VerifyEventRoundTripAsync((TurnEvent)events[1]).ConfigureAwait(false);
        await VerifyEventRoundTripAsync((TranscriptItemEvent)events[2]).ConfigureAwait(false);
        await VerifyEventRoundTripAsync((ContentDeltaEvent)events[3]).ConfigureAwait(false);
        await VerifyInteractionRequestedRoundTripAsync((InteractionRequestedEvent)events[4]).ConfigureAwait(false);
        await VerifyEventRoundTripAsync((InteractionResolvedEvent)events[5]).ConfigureAwait(false);
        await VerifyEventRoundTripAsync((SendAdmittedEvent)events[6]).ConfigureAwait(false);
        await VerifyEventRoundTripAsync((UsageObservedEvent)events[7]).ConfigureAwait(false);
        await VerifyEventRoundTripAsync((QuotaObservedEvent)events[8]).ConfigureAwait(false);
        await VerifyEventRoundTripAsync((AgentProcessEvent)events[9]).ConfigureAwait(false);
        await VerifyEventRoundTripAsync((NoticeEvent)events[10]).ConfigureAwait(false);
        await VerifyEventRoundTripAsync((FlowControlEvent)events[11]).ConfigureAwait(false);
    }

    [Test]
    public async Task AgentEvent_Optional_Timestamp_And_Decimal_Fields_Preserve_Ticks_Offset_And_Precision()
    {
        SessionStateChangedEvent stateEvt = CreateStateChangedEvent();
        SessionStateChangedEvent decodedState = await VerifyEventRoundTripAsync(stateEvt).ConfigureAwait(false);
        await AssertTimestampOffsetAsync(decodedState.WakeAtUtc, LaterPosOffset).ConfigureAwait(false);

        TurnEvent turnEvt = CreateTurnEvent();
        TurnEvent decodedTurn = await VerifyEventRoundTripAsync(turnEvt).ConfigureAwait(false);
        await AssertTimestampOffsetAsync(decodedTurn.QuotaResetAtUtc, LaterPosOffset).ConfigureAwait(false);

        QuotaObservedEvent quotaEvt = CreateQuotaObservedEvent();
        QuotaObservedEvent decodedQuota = await VerifyEventRoundTripAsync(quotaEvt).ConfigureAwait(false);
        await AssertTimestampOffsetAsync(decodedQuota.ResetsAtUtc, PosFiveThirtyOffset).ConfigureAwait(false);

        UsageObservedEvent usageWithCost = CreateUsageObservedEvent(estimatedCostUsd: 1.234567890123456789m);
        UsageObservedEvent decodedUsage = await VerifyEventRoundTripAsync(usageWithCost).ConfigureAwait(false);
        await Assert.That(decodedUsage.EstimatedCostUsd).IsEqualTo(1.234567890123456789m);

        UsageObservedEvent usageNoCost = usageWithCost with { EstimatedCostUsd = null, EventId = "evt-usage-null-cost" };
        UsageObservedEvent decodedNoCost = await VerifyEventRoundTripAsync(usageNoCost).ConfigureAwait(false);
        await Assert.That(decodedNoCost.EstimatedCostUsd).IsNull();
    }

    [Test]
    public async Task SessionSnapshot_RoundTrips_Losslessly()
    {
        SessionSnapshot expected = CreateSessionSnapshot();
        ReadOnlyMemory<byte> payload = Serializer.Serialize(expected);
        SessionSnapshot actual = Serializer.Deserialize<SessionSnapshot>(payload.Span);

        await AssertSnapshotScalarsAsync(actual, expected).ConfigureAwait(false);
        await Assert.That(actual.ActiveProcess).IsEqualTo(expected.ActiveProcess);
        await AssertTimestampOffsetAsync(actual.WakeAtUtc, PosFiveThirtyOffset).ConfigureAwait(false);
        await AssertTimestampOffsetAsync(actual.UpdatedAtUtc, NegSixOffset).ConfigureAwait(false);
        await Assert.That(actual.AdmittedSendKeys.Count).IsEqualTo(2);
        await Assert.That(actual.AdmittedSendKeys.Contains("send-key-1")).IsTrue();
        await Assert.That(actual.AdmittedSendKeys.Contains("send-key-2")).IsTrue();
        await Assert.That(actual.PendingInteractions.Count).IsEqualTo(1);
        await AssertPendingInteractionAsync(actual.PendingInteractions["int-1"], expected.PendingInteractions["int-1"]).ConfigureAwait(false);
    }

    [Test]
    public async Task SessionSummary_And_SummaryLists_RoundTrip_Losslessly()
    {
        SessionSummary first = CreateSummary("sess-sum-1", AgentProviderId.Claude, SessionState.RunningTurn, 12.3456789m, NegSixOffset);
        SessionSummary second = CreateSummary("sess-sum-2", AgentProviderId.Grok, SessionState.AsleepIdle, 0.0005m, PosFiveThirtyOffset) with
        {
            AgentSlug = null,
        };

        SessionSummary decodedSingle = Serializer.Deserialize<SessionSummary>(Serializer.Serialize(first).Span);
        await AssertSummaryAsync(decodedSingle, first).ConfigureAwait(false);

        IReadOnlyList<SessionSummary> readonlyList = [first, second];
        IReadOnlyList<SessionSummary> decodedReadonly = Serializer.Deserialize<IReadOnlyList<SessionSummary>>(Serializer.Serialize(readonlyList).Span);
        await Assert.That(decodedReadonly.Count).IsEqualTo(2);
        await AssertSummaryAsync(decodedReadonly[0], first).ConfigureAwait(false);
        await AssertSummaryAsync(decodedReadonly[1], second).ConfigureAwait(false);

        List<SessionSummary> mutableList = [second, first];
        List<SessionSummary> decodedList = Serializer.Deserialize<List<SessionSummary>>(Serializer.Serialize(mutableList).Span);
        await Assert.That(decodedList.Count).IsEqualTo(2);
        await AssertSummaryAsync(decodedList[0], second).ConfigureAwait(false);
        await AssertSummaryAsync(decodedList[1], first).ConfigureAwait(false);
    }

    [Test]
    public async Task SessionFilter_TurnResult_And_TurnUsage_RoundTrip_Losslessly()
    {
        SessionFilter populatedFilter = new() { Provider = AgentProviderId.Antigravity, AgentSlug = "architect", State = SessionState.WaitingExternal, RunId = TestRunId };
        await Assert.That(Serializer.Deserialize<SessionFilter>(Serializer.Serialize(populatedFilter).Span)).IsEqualTo(populatedFilter);
        SessionFilter emptyFilter = new();
        await Assert.That(Serializer.Deserialize<SessionFilter>(Serializer.Serialize(emptyFilter).Span)).IsEqualTo(emptyFilter);

        TurnUsage usage = new() { InputTokens = 1000, OutputTokens = 450, CacheReadTokens = 800, CacheWriteTokens = 200, EstimatedCostUsd = 0.000123456789m };
        await Assert.That(Serializer.Deserialize<TurnUsage>(Serializer.Serialize(usage).Span)).IsEqualTo(usage);
        TurnUsage usageNullCost = usage with { EstimatedCostUsd = null };
        await Assert.That(Serializer.Deserialize<TurnUsage>(Serializer.Serialize(usageNullCost).Span)).IsEqualTo(usageNullCost);

        TurnResult result = CreateTurnResult(usage);
        TurnResult decodedResult = Serializer.Deserialize<TurnResult>(Serializer.Serialize(result).Span);
        await AssertTurnResultAsync(decodedResult, result).ConfigureAwait(false);
    }

    [Test]
    public async Task PendingInteraction_InteractionResolution_And_WorkerNodeInfo_RoundTrip_Losslessly()
    {
        PendingInteraction interaction = CreatePendingInteraction();
        PendingInteraction decodedInteraction = Serializer.Deserialize<PendingInteraction>(Serializer.Serialize(interaction).Span);
        await AssertPendingInteractionAsync(decodedInteraction, interaction).ConfigureAwait(false);

        InteractionResolution resolution = new()
        {
            InteractionId = "int-1",
            Outcome = "approved",
            OptionId = "opt-a",
            ResolvedBy = "operator@example.com",
            FeedbackJson = "{\"note\":\"lgtm\"}",
        };
        await Assert.That(Serializer.Deserialize<InteractionResolution>(Serializer.Serialize(resolution).Span)).IsEqualTo(resolution);

        WorkerNodeInfo worker = CreateWorkerNodeInfo();
        WorkerNodeInfo decodedWorker = Serializer.Deserialize<WorkerNodeInfo>(Serializer.Serialize(worker).Span);
        await Assert.That(decodedWorker.WorkerId).IsEqualTo(worker.WorkerId);
        await Assert.That(decodedWorker.SupportedProviders.SequenceEqual(worker.SupportedProviders)).IsTrue();
        await Assert.That(decodedWorker.PlacementTags.SequenceEqual(worker.PlacementTags, StringComparer.Ordinal)).IsTrue();
        await Assert.That(decodedWorker.HostCapabilities.SequenceEqual(worker.HostCapabilities, StringComparer.Ordinal)).IsTrue();
        await Assert.That(decodedWorker.MaxConcurrency).IsEqualTo(worker.MaxConcurrency);
        await Assert.That(decodedWorker.ActiveSlots).IsEqualTo(worker.ActiveSlots);
        await AssertTimestampOffsetAsync(decodedWorker.LastHeartbeatUtc, PosFiveThirtyOffset).ConfigureAwait(false);
    }

    [Test]
    public async Task EffectWireEnvelope_All_Six_Kinds_RoundTrip_Losslessly()
    {
        EffectWireEnvelope[] envelopes = CreateAllSixEffectEnvelopes();
        await Assert.That(envelopes.Select(static e => e.Kind).Distinct().Count()).IsEqualTo(6);

        foreach (EffectWireEnvelope expected in envelopes)
        {
            ReadOnlyMemory<byte> payload = Serializer.Serialize(expected);
            EffectWireEnvelope actual = Serializer.Deserialize<EffectWireEnvelope>(payload.Span);
            await AssertEffectEnvelopeAsync(actual, expected).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task EffectWireEnvelope_StrictHost_RoutingMode_And_Node_Targeting_RoundTrip_Losslessly()
    {
        EffectWireEnvelope expected = CreateEnvelopeBase("eff-strict-1", EffectWireKind.CustomWork) with
        {
            RoutingMode = (int)RoutingMode.StrictHost,
            PreferredWorkerId = new WorkerId("worker-strict-node-7"),
            PlacementTags = ["gpu", "region-eu-central"],
            RequiredHostCapabilities = ["bw-daemon-socket", "sandbox"],
            CacheWarmUntilUtc = null,
            CustomWork = new CustomWorkWireEffect("fx.cancel_agent", "{\"nodeId\":\"n-42\",\"reason\":\"timeout\"}"),
        };

        ReadOnlyMemory<byte> fromMemory = Serializer.Serialize(expected);
        EffectWireEnvelope decodedFromMemory = Serializer.Deserialize<EffectWireEnvelope>(fromMemory.Span);
        await AssertEffectEnvelopeAsync(decodedFromMemory, expected).ConfigureAwait(false);
        await Assert.That(decodedFromMemory.RoutingMode).IsEqualTo(3);
        await Assert.That(decodedFromMemory.CacheWarmUntilUtc).IsNull();

        System.Buffers.ArrayBufferWriter<byte> bufferWriter = new();
        Serializer.Serialize(expected, bufferWriter);
        await Assert.That(bufferWriter.WrittenSpan.SequenceEqual(fromMemory.Span)).IsTrue();

        EffectWireEnvelope decodedFromWriter = Serializer.Deserialize<EffectWireEnvelope>(bufferWriter.WrittenSpan);
        await AssertEffectEnvelopeAsync(decodedFromWriter, expected).ConfigureAwait(false);
        await Assert.That(decodedFromWriter.RoutingMode).IsEqualTo(3);
    }

    [Test]
    public async Task EffectWireResult_RoundTrips_Losslessly_With_Nullable_Finding_Fields()
    {
        EffectWireResult expected = new()
        {
            EffectId = "eff-res-1",
            IdempotencyKey = "idem-res-1",
            Succeeded = false,
            OutputJson = "{\"gate\":\"review\"}",
            ErrorMessage = "One blocking finding detected.",
            CompletedAtUtc = PosFiveThirtyOffset,
            Findings =
            [
                new GateFindingWireItem("lint", "warning", "Unused import", "src/App.cs", 42),
                new GateFindingWireItem("policy", "error", "Missing header", Path: null, Line: null),
            ],
        };

        EffectWireResult actual = Serializer.Deserialize<EffectWireResult>(Serializer.Serialize(expected).Span);
        await Assert.That(actual.EffectId).IsEqualTo(expected.EffectId);
        await Assert.That(actual.IdempotencyKey).IsEqualTo(expected.IdempotencyKey);
        await Assert.That(actual.Succeeded).IsEqualTo(expected.Succeeded);
        await Assert.That(actual.OutputJson).IsEqualTo(expected.OutputJson);
        await Assert.That(actual.ErrorMessage).IsEqualTo(expected.ErrorMessage);
        await AssertTimestampOffsetAsync(actual.CompletedAtUtc, PosFiveThirtyOffset).ConfigureAwait(false);
        await Assert.That(actual.Findings.SequenceEqual(expected.Findings)).IsTrue();
    }

    [Test]
    public async Task ForwardCompatibility_Unknown_Future_Protobuf_Tags_Are_Ignored_Without_Data_Loss()
    {
        UsageObservedEvent expectedEvent = CreateUsageObservedEvent(estimatedCostUsd: 3.141592653589793238m);
        byte[] extendedEventBytes = AppendUnknownFutureFields(Serializer.Serialize<AgentEvent>(expectedEvent).Span, 987654321UL, "future-event-field-v2");
        AgentEvent decodedBase = Serializer.Deserialize<AgentEvent>(extendedEventBytes);
        UsageObservedEvent decodedEvent = (UsageObservedEvent)decodedBase;

        await Assert.That(decodedEvent).IsEqualTo(expectedEvent);
        await Assert.That(decodedEvent.Sequence).IsEqualTo(expectedEvent.Sequence);
        await Assert.That(decodedEvent.EstimatedCostUsd).IsEqualTo(expectedEvent.EstimatedCostUsd);
        await AssertTimestampOffsetAsync(decodedEvent.SourceTimestampUtc, NegSixOffset).ConfigureAwait(false);
        await AssertTimestampOffsetAsync(decodedEvent.PublishedAtUtc, PosFiveThirtyOffset).ConfigureAwait(false);

        EffectWireEnvelope expectedEnvelope = CreateAllSixEffectEnvelopes()[0];
        byte[] extendedEnvelopeBytes = AppendUnknownFutureFields(Serializer.Serialize(expectedEnvelope).Span, 135792468UL, "future-effect-field-v2");
        EffectWireEnvelope decodedEnvelope = Serializer.Deserialize<EffectWireEnvelope>(extendedEnvelopeBytes);
        await AssertEffectEnvelopeAsync(decodedEnvelope, expectedEnvelope).ConfigureAwait(false);
    }

    [Test]
    public async Task Serializer_Metadata_Guards_And_Proto_Schema_Contracts_Hold()
    {
        await Assert.That(Serializer.ContentType).IsEqualTo("application/x-protobuf");
        await Assert.That(Serializer.SchemaVersion).IsEqualTo("agentsdk.protobuf.v1");

        await Assert.That(() => Serializer.Serialize<AgentEvent>(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => Serializer.Serialize<EffectWireEnvelope>(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => Serializer.Serialize<SessionSnapshot>(null!)).Throws<ArgumentNullException>();

        await Assert.That(() => Serializer.Serialize("unsupported-string")).Throws<NotSupportedException>();
        await Assert.That(() => Serializer.Deserialize<string>([])).Throws<NotSupportedException>();

        ReadOnlyMemory<byte> noticePayload = Serializer.Serialize<AgentEvent>(CreateNoticeEvent());
        await Assert.That(() => Serializer.Deserialize<TurnEvent>(noticePayload.Span)).Throws<InvalidDataException>();

        string repoRoot = FindRepositoryRoot();
        await AssertProtoSchemaFileAsync(Path.Combine(repoRoot, SessionProtoRelativePath), "package agentsdk.session.v1;").ConfigureAwait(false);
        await AssertProtoSchemaFileAsync(Path.Combine(repoRoot, EffectProtoRelativePath), "package agentsdk.effect.v1;").ConfigureAwait(false);
    }

    [Test]
    public async Task Serialize_To_BufferWriter_Matches_Serialize_Byte_For_Byte_Across_All_Types()
    {
        System.Buffers.ArrayBufferWriter<byte> writer = new();

        void AssertSame<T>(T value)
        {
            writer.Clear();
            Serializer.Serialize(value, writer);
            ReadOnlyMemory<byte> fromMemory = Serializer.Serialize(value);
            if (!writer.WrittenSpan.SequenceEqual(fromMemory.Span))
            {
                throw new InvalidOperationException($"BufferWriter output differed from ReadOnlyMemory output for {typeof(T).Name}.");
            }
        }

        AssertSame<AgentEvent>(CreateAllTwelveEvents()[3]); // ContentDeltaEvent fast path
        AssertSame(CreateAllTwelveEvents()[3]);
        AssertSame<AgentEvent>(CreateTurnEvent());
        AssertSame(CreateSessionSnapshot());
        SessionSummary summary = CreateSummary("sess-bw", AgentProviderId.Claude, SessionState.WarmIdle, 1.25m, NegSixOffset);
        AssertSame(summary);
        AssertSame<IReadOnlyList<SessionSummary>>([summary]);
        AssertSame(new SessionFilter { Provider = AgentProviderId.Claude, State = SessionState.WarmIdle });
        TurnUsage usage = new() { InputTokens = 10, OutputTokens = 20, EstimatedCostUsd = 0.01m };
        AssertSame(usage);
        AssertSame(CreateTurnResult(usage));
        AssertSame(CreatePendingInteraction());
        AssertSame(new InteractionResolution { InteractionId = "i1", Outcome = "ok" });
        AssertSame(CreateWorkerNodeInfo());
        AssertSame(CreateAllSixEffectEnvelopes()[0]);
        AssertSame(new EffectWireResult { EffectId = "e1", IdempotencyKey = "k1", Succeeded = true, CompletedAtUtc = PosFiveThirtyOffset });

        await Assert.That(() => Serializer.Serialize<AgentEvent>(null!, writer)).Throws<ArgumentNullException>();
        await Assert.That(() => Serializer.Serialize<AgentEvent>(CreateTurnEvent(), null!)).Throws<ArgumentNullException>();
        await Assert.That(() => Serializer.Serialize("unsupported", writer)).Throws<NotSupportedException>();
    }

    [Test]
    public async Task ContentDelta_FastPath_Handles_Defaults_Unicode_NegativeOffset_And_UnknownTags()
    {
        ContentDeltaEvent empty = new()
        {
            SessionId = new SessionId("s"),
            Sequence = 0,
            JournalEpoch = string.Empty,
            WorkerEpoch = 0,
            AgentEpoch = 0,
            SourceLine = 0,
            SourceTimestampUtc = DateTimeOffset.UnixEpoch,
            PublishedAtUtc = DateTimeOffset.UnixEpoch,
            EventId = string.Empty,
            ItemId = string.Empty,
            ByteOffset = 0,
            DeltaText = string.Empty,
        };

        ReadOnlyMemory<byte> emptyBytes = Serializer.Serialize<AgentEvent>(empty);
        ContentDeltaEvent rtEmpty = (ContentDeltaEvent)Serializer.Deserialize<AgentEvent>(emptyBytes.Span);
        await Assert.That(rtEmpty).IsEqualTo(empty);

        ContentDeltaEvent unicode = new()
        {
            SessionId = TestSessionId,
            Sequence = 42,
            JournalEpoch = "j-utf8",
            WorkerEpoch = 3,
            AgentEpoch = 9,
            SourceLine = 1001,
            SourceTimestampUtc = NegSixOffset,
            PublishedAtUtc = PosFiveThirtyOffset,
            EventId = "evt-utf8",
            ItemId = "item-🚀",
            ByteOffset = 987_654_321UL,
            DeltaText = "héllo 世界 🎉",
        };

        ReadOnlyMemory<byte> unicodeBytes = Serializer.Serialize(unicode);
        byte[] withUnknowns = AppendUnknownFutureFields(unicodeBytes.Span, 555UL, "future-v2");
        ContentDeltaEvent rtUnicode = Serializer.Deserialize<ContentDeltaEvent>(withUnknowns);
        await Assert.That(rtUnicode).IsEqualTo(unicode);
        await AssertTimestampOffsetAsync(rtUnicode.SourceTimestampUtc, NegSixOffset).ConfigureAwait(false);
        await AssertTimestampOffsetAsync(rtUnicode.PublishedAtUtc, PosFiveThirtyOffset).ConfigureAwait(false);
    }

    [Test]
    public async Task Unknown_Envelope_Field_Returns_UnknownAgentEvent_With_Field_Discriminator()
    {
        byte[] unknownOnly;
        using (MemoryStream ms = new())
        {
            using (CodedOutputStream output = new(ms, leaveOpen: true))
            {
                output.WriteTag(1, WireFormat.WireType.LengthDelimited);
                output.WriteString("sess-future");
                output.WriteTag(90, WireFormat.WireType.LengthDelimited);
                output.WriteString("future-payload");
                output.Flush();
            }

            unknownOnly = ms.ToArray();
        }

        AgentEvent decoded = Serializer.Deserialize<AgentEvent>(unknownOnly);
        await Assert.That(decoded).IsTypeOf<UnknownAgentEvent>();
        UnknownAgentEvent unknown = (UnknownAgentEvent)decoded;
        await Assert.That(unknown.RawDiscriminator).IsEqualTo("protobuf:field_90");
        await Assert.That(unknown.SessionId).IsEqualTo(new SessionId("sess-future"));
    }

    private static async Task<TEvent> VerifyEventRoundTripAsync<TEvent>(TEvent expected)
        where TEvent : AgentEvent
    {
        ReadOnlyMemory<byte> baseBytes = Serializer.Serialize<AgentEvent>(expected);
        ReadOnlyMemory<byte> concreteBytes = Serializer.Serialize(expected);

        AgentEvent fromBase = Serializer.Deserialize<AgentEvent>(baseBytes.Span);
        TEvent fromConcrete = Serializer.Deserialize<TEvent>(concreteBytes.Span);

        await Assert.That(fromBase.GetType()).IsEqualTo(typeof(TEvent));
        await Assert.That(baseBytes.Span.SequenceEqual(concreteBytes.Span)).IsTrue();
        await Assert.That((TEvent)fromBase).IsEqualTo(expected);
        await Assert.That(fromConcrete).IsEqualTo(expected);
        await AssertEventHeaderAsync(fromConcrete, expected).ConfigureAwait(false);
        return fromConcrete;
    }

    private static async Task VerifyInteractionRequestedRoundTripAsync(InteractionRequestedEvent expected)
    {
        ReadOnlyMemory<byte> baseBytes = Serializer.Serialize<AgentEvent>(expected);
        ReadOnlyMemory<byte> concreteBytes = Serializer.Serialize(expected);

        InteractionRequestedEvent fromBase = (InteractionRequestedEvent)Serializer.Deserialize<AgentEvent>(baseBytes.Span);
        InteractionRequestedEvent fromConcrete = Serializer.Deserialize<InteractionRequestedEvent>(concreteBytes.Span);

        await Assert.That(baseBytes.Span.SequenceEqual(concreteBytes.Span)).IsTrue();
        await AssertEventHeaderAsync(fromBase, expected).ConfigureAwait(false);
        await AssertEventHeaderAsync(fromConcrete, expected).ConfigureAwait(false);
        await Assert.That(fromConcrete.InteractionId).IsEqualTo(expected.InteractionId);
        await Assert.That(fromConcrete.Kind).IsEqualTo(expected.Kind);
        await Assert.That(fromConcrete.Title).IsEqualTo(expected.Title);
        await Assert.That(fromConcrete.PayloadJson).IsEqualTo(expected.PayloadJson);
        await Assert.That(fromConcrete.Options.SequenceEqual(expected.Options)).IsTrue();
        await Assert.That(fromBase.Options.SequenceEqual(expected.Options)).IsTrue();
    }

    private static async Task AssertEventHeaderAsync(AgentEvent actual, AgentEvent expected)
    {
        await Assert.That(actual.SessionId).IsEqualTo(expected.SessionId);
        await Assert.That(actual.Sequence).IsEqualTo(expected.Sequence);
        await Assert.That(actual.JournalEpoch).IsEqualTo(expected.JournalEpoch);
        await Assert.That(actual.WorkerEpoch).IsEqualTo(expected.WorkerEpoch);
        await Assert.That(actual.AgentEpoch).IsEqualTo(expected.AgentEpoch);
        await Assert.That(actual.SourceLine).IsEqualTo(expected.SourceLine);
        await Assert.That(actual.EventId).IsEqualTo(expected.EventId);
        await AssertTimestampOffsetAsync(actual.SourceTimestampUtc, expected.SourceTimestampUtc).ConfigureAwait(false);
        await AssertTimestampOffsetAsync(actual.PublishedAtUtc, expected.PublishedAtUtc).ConfigureAwait(false);
    }

    private static async Task AssertTimestampOffsetAsync(DateTimeOffset actual, DateTimeOffset expected)
    {
        await Assert.That(actual.Ticks).IsEqualTo(expected.Ticks);
        await Assert.That(actual.UtcTicks).IsEqualTo(expected.UtcTicks);
        await Assert.That(actual.Offset).IsEqualTo(expected.Offset);
    }

    private static async Task AssertTimestampOffsetAsync(DateTimeOffset? actual, DateTimeOffset expected)
    {
        await Assert.That(actual.HasValue).IsTrue();
        await AssertTimestampOffsetAsync(actual!.Value, expected).ConfigureAwait(false);
    }

    private static async Task AssertSnapshotScalarsAsync(SessionSnapshot actual, SessionSnapshot expected)
    {
        await Assert.That(actual.SessionId).IsEqualTo(expected.SessionId);
        await Assert.That(actual.Provider).IsEqualTo(expected.Provider);
        await Assert.That(actual.RunId).IsEqualTo(expected.RunId);
        await Assert.That(actual.AgentSlug).IsEqualTo(expected.AgentSlug);
        await Assert.That(actual.AccountId).IsEqualTo(expected.AccountId);
        await Assert.That(actual.State).IsEqualTo(expected.State);
        await Assert.That(actual.LastSequence).IsEqualTo(expected.LastSequence);
        await Assert.That(actual.JournalEpoch).IsEqualTo(expected.JournalEpoch);
        await Assert.That(actual.WorkerEpoch).IsEqualTo(expected.WorkerEpoch);
        await Assert.That(actual.AgentEpoch).IsEqualTo(expected.AgentEpoch);
        await Assert.That(actual.VendorSessionId).IsEqualTo(expected.VendorSessionId);
        await Assert.That(actual.ActiveTurnId).IsEqualTo(expected.ActiveTurnId);
        await Assert.That(actual.CompletedTurns).IsEqualTo(expected.CompletedTurns);
        await Assert.That(actual.TotalInputTokens).IsEqualTo(expected.TotalInputTokens);
        await Assert.That(actual.TotalOutputTokens).IsEqualTo(expected.TotalOutputTokens);
        await Assert.That(actual.TotalCacheReadTokens).IsEqualTo(expected.TotalCacheReadTokens);
        await Assert.That(actual.TotalCacheWriteTokens).IsEqualTo(expected.TotalCacheWriteTokens);
        await Assert.That(actual.TotalSpentUsd).IsEqualTo(expected.TotalSpentUsd);
        await Assert.That(actual.LastCacheReadRatio).IsEqualTo(expected.LastCacheReadRatio);
        await Assert.That(actual.SleepReason).IsEqualTo(expected.SleepReason);
        await Assert.That(actual.LastDetail).IsEqualTo(expected.LastDetail);
        await Assert.That(actual.ParentSessionId).IsEqualTo(expected.ParentSessionId);
        await Assert.That(actual.Depth).IsEqualTo(expected.Depth);
        await Assert.That(actual.LastProcessedSourceLine).IsEqualTo(expected.LastProcessedSourceLine);
        await Assert.That(actual.ConsecutiveProcessFailures).IsEqualTo(expected.ConsecutiveProcessFailures);
    }

    private static async Task AssertSummaryAsync(SessionSummary actual, SessionSummary expected)
    {
        await Assert.That(actual).IsEqualTo(expected);
        await AssertTimestampOffsetAsync(actual.UpdatedAtUtc, expected.UpdatedAtUtc).ConfigureAwait(false);
    }

    private static async Task AssertPendingInteractionAsync(PendingInteraction actual, PendingInteraction expected)
    {
        await Assert.That(actual.InteractionId).IsEqualTo(expected.InteractionId);
        await Assert.That(actual.Kind).IsEqualTo(expected.Kind);
        await Assert.That(actual.Title).IsEqualTo(expected.Title);
        await Assert.That(actual.PayloadJson).IsEqualTo(expected.PayloadJson);
        await Assert.That(actual.Options.SequenceEqual(expected.Options)).IsTrue();
        await AssertTimestampOffsetAsync(actual.RequestedAtUtc, expected.RequestedAtUtc).ConfigureAwait(false);
    }

    private static async Task AssertTurnResultAsync(TurnResult actual, TurnResult expected)
    {
        await Assert.That(actual.SessionId).IsEqualTo(expected.SessionId);
        await Assert.That(actual.TurnId).IsEqualTo(expected.TurnId);
        await Assert.That(actual.SendKey).IsEqualTo(expected.SendKey);
        await Assert.That(actual.Outcome).IsEqualTo(expected.Outcome);
        await Assert.That(actual.ResponseText).IsEqualTo(expected.ResponseText);
        await Assert.That(actual.StructuredOutputJson).IsEqualTo(expected.StructuredOutputJson);
        await Assert.That(actual.DurationMs).IsEqualTo(expected.DurationMs);
        await Assert.That(actual.Usage).IsEqualTo(expected.Usage);
        await Assert.That(actual.PendingInteractions.Count).IsEqualTo(expected.PendingInteractions.Count);
        await AssertPendingInteractionAsync(actual.PendingInteractions[0], expected.PendingInteractions[0]).ConfigureAwait(false);
    }

    private static async Task AssertEffectEnvelopeAsync(EffectWireEnvelope actual, EffectWireEnvelope expected)
    {
        await Assert.That(actual.EffectId).IsEqualTo(expected.EffectId);
        await Assert.That(actual.IdempotencyKey).IsEqualTo(expected.IdempotencyKey);
        await Assert.That(actual.RootRunId).IsEqualTo(expected.RootRunId);
        await Assert.That(actual.PriorityLane).IsEqualTo(expected.PriorityLane);
        await Assert.That(actual.RoutingMode).IsEqualTo(expected.RoutingMode);
        await Assert.That(actual.PreferredWorkerId).IsEqualTo(expected.PreferredWorkerId);
        await Assert.That(actual.PreferredAccountId).IsEqualTo(expected.PreferredAccountId);
        await Assert.That(actual.RequiredProvider).IsEqualTo(expected.RequiredProvider);
        await Assert.That(actual.FallbackProviders.SequenceEqual(expected.FallbackProviders)).IsTrue();
        await Assert.That(actual.PlacementTags.SequenceEqual(expected.PlacementTags, StringComparer.Ordinal)).IsTrue();
        await Assert.That(actual.RequiredHostCapabilities.SequenceEqual(expected.RequiredHostCapabilities, StringComparer.Ordinal)).IsTrue();
        await Assert.That(actual.MaxDeliver).IsEqualTo(expected.MaxDeliver);
        await Assert.That(actual.AckWaitMs).IsEqualTo(expected.AckWaitMs);
        if (expected.CacheWarmUntilUtc is { } expectedCacheWarmUntilUtc)
        {
            await AssertTimestampOffsetAsync(actual.CacheWarmUntilUtc, expectedCacheWarmUntilUtc).ConfigureAwait(false);
        }
        else
        {
            await Assert.That(actual.CacheWarmUntilUtc).IsNull();
        }
        await Assert.That(actual.Kind).IsEqualTo(expected.Kind);
        await Assert.That(actual.SpawnAgent).IsEqualTo(expected.SpawnAgent);
        await Assert.That(actual.EvaluateGate).IsEqualTo(expected.EvaluateGate);
        await Assert.That(actual.ParkForHuman).IsEqualTo(expected.ParkForHuman);
        await Assert.That(actual.Escalate).IsEqualTo(expected.Escalate);
        await Assert.That(actual.CompleteRun).IsEqualTo(expected.CompleteRun);
        await Assert.That(actual.CustomWork).IsEqualTo(expected.CustomWork);
    }

    private static async Task AssertProtoSchemaFileAsync(string path, string expectedPackageDeclaration)
    {
        await Assert.That(File.Exists(path)).IsTrue();
        string content = await File.ReadAllTextAsync(path).ConfigureAwait(false);
        await Assert.That(content.Contains("syntax = \"proto3\";", StringComparison.Ordinal)).IsTrue();
        await Assert.That(content.Contains(expectedPackageDeclaration, StringComparison.Ordinal)).IsTrue();
    }

    private static byte[] AppendUnknownFutureFields(ReadOnlySpan<byte> payload, ulong varintValue, string utf8Value)
    {
        using MemoryStream stream = new();
        stream.Write(payload);
        using (CodedOutputStream output = new(stream, leaveOpen: true))
        {
            output.WriteTag(90, WireFormat.WireType.Varint);
            output.WriteUInt64(varintValue);
            output.WriteTag(91, WireFormat.WireType.LengthDelimited);
            output.WriteString(utf8Value);
            output.Flush();
        }

        return stream.ToArray();
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, SessionProtoRelativePath)))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository root containing '{SessionProtoRelativePath}' from '{AppContext.BaseDirectory}'.");
    }

    private static AgentEvent[] CreateAllTwelveEvents() =>
    [
        CreateStateChangedEvent(),
        CreateTurnEvent(),
        new TranscriptItemEvent
        {
            SessionId = TestSessionId, Sequence = 300_000_000_003UL, JournalEpoch = "j1", WorkerEpoch = 2, AgentEpoch = 7, SourceLine = 103,
            SourceTimestampUtc = NegSixOffset, PublishedAtUtc = PosFiveThirtyOffset, EventId = "evt-item",
            ItemId = "item-1", Kind = "tool_result", IsCompleted = true, Text = "ok", ToolName = "shell",
            ToolInputJson = "{\"cmd\":\"echo ok\"}", IsError = false, ToolCallId = "call-1",
        },
        new ContentDeltaEvent
        {
            SessionId = TestSessionId, Sequence = 0UL, JournalEpoch = "j1", WorkerEpoch = 2, AgentEpoch = 7, SourceLine = 104,
            SourceTimestampUtc = NegSixOffset, PublishedAtUtc = PosFiveThirtyOffset, EventId = "evt-delta",
            ItemId = "item-1", ByteOffset = 4096UL, DeltaText = "streaming chunk",
        },
        new InteractionRequestedEvent
        {
            SessionId = TestSessionId, Sequence = 300_000_000_005UL, JournalEpoch = "j1", WorkerEpoch = 2, AgentEpoch = 7, SourceLine = 105,
            SourceTimestampUtc = NegSixOffset, PublishedAtUtc = PosFiveThirtyOffset, EventId = "evt-int-req",
            InteractionId = "int-1", Kind = "plan_approval", Title = "Approve plan?", PayloadJson = "{\"step\":2}",
            Options = [new("opt-a", "Approve", "Proceed immediately"), new("opt-b", "Reject")],
        },
        new InteractionResolvedEvent
        {
            SessionId = TestSessionId, Sequence = 300_000_000_006UL, JournalEpoch = "j1", WorkerEpoch = 2, AgentEpoch = 7, SourceLine = 106,
            SourceTimestampUtc = NegSixOffset, PublishedAtUtc = PosFiveThirtyOffset, EventId = "evt-int-res",
            InteractionId = "int-1", Outcome = "approved", OptionId = "opt-a", ResolvedBy = "user-1", FeedbackJson = "{\"ok\":true}",
        },
        new SendAdmittedEvent
        {
            SessionId = TestSessionId, Sequence = 300_000_000_007UL, JournalEpoch = "j1", WorkerEpoch = 2, AgentEpoch = 7, SourceLine = 107,
            SourceTimestampUtc = NegSixOffset, PublishedAtUtc = PosFiveThirtyOffset, EventId = "evt-send",
            SendKey = "send-key-1", Verb = "prompt", Text = "implement feature", SenderId = "caller-1", HopCount = 2,
        },
        CreateUsageObservedEvent(estimatedCostUsd: 1.234567890123456789m),
        CreateQuotaObservedEvent(),
        new AgentProcessEvent
        {
            SessionId = TestSessionId, Sequence = 300_000_000_010UL, JournalEpoch = "j1", WorkerEpoch = 2, AgentEpoch = 7, SourceLine = 110,
            SourceTimestampUtc = NegSixOffset, PublishedAtUtc = PosFiveThirtyOffset, EventId = "evt-proc",
            Phase = "exited", ProcessId = 4242, ProcessIdentity = new ProcessIdentity(4242, NegSixOffset.UtcTicks, 1001),
            VendorSessionId = "vendor-abc", AgentVersion = "2.1.0", ExitReason = ProcessExitReason.MemoryLimitExceeded, ExitCode = 137,
        },
        CreateNoticeEvent(),
        new FlowControlEvent
        {
            SessionId = TestSessionId, Sequence = 0UL, JournalEpoch = "j1", WorkerEpoch = 2, AgentEpoch = 7, SourceLine = 112,
            SourceTimestampUtc = NegSixOffset, PublishedAtUtc = PosFiveThirtyOffset, EventId = "evt-flow",
            Kind = "replay_complete", HeadSequence = 9_999_999_999UL, Detail = "caught up",
        },
    ];

    private static SessionStateChangedEvent CreateStateChangedEvent() => new()
    {
        SessionId = TestSessionId,
        Sequence = 300_000_000_001UL,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 7,
        SourceLine = 101,
        SourceTimestampUtc = NegSixOffset,
        PublishedAtUtc = PosFiveThirtyOffset,
        EventId = "evt-state",
        State = SessionState.WaitingExternal,
        Detail = "quota backoff",
        SleepReason = "quota",
        WakeAtUtc = LaterPosOffset,
    };

    private static TurnEvent CreateTurnEvent() => new()
    {
        SessionId = TestSessionId,
        Sequence = 300_000_000_002UL,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 7,
        SourceLine = 102,
        SourceTimestampUtc = NegSixOffset,
        PublishedAtUtc = PosFiveThirtyOffset,
        EventId = "evt-turn",
        TurnId = "turn-42",
        IsCompleted = true,
        PromptKey = "send-key-1",
        Outcome = TurnOutcome.QuotaLimit,
        StopReason = "rate_limit",
        DurationMs = 15_432,
        QuotaResetAtUtc = LaterPosOffset,
        StructuredOutputJson = "{\"done\":false}",
    };

    private static UsageObservedEvent CreateUsageObservedEvent(decimal? estimatedCostUsd) => new()
    {
        SessionId = TestSessionId,
        Sequence = 300_000_000_008UL,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 7,
        SourceLine = 108,
        SourceTimestampUtc = NegSixOffset,
        PublishedAtUtc = PosFiveThirtyOffset,
        EventId = "evt-usage",
        TurnId = "turn-42",
        Model = "claude-sonnet-4",
        InputTokens = 12_000,
        OutputTokens = 3_400,
        CacheReadTokens = 80_000,
        CacheWrite5mTokens = 5_000,
        CacheWrite1hTokens = 1_500,
        ContextWindowTokens = 200_000,
        EstimatedCostUsd = estimatedCostUsd,
        IsTurnTotal = true,
    };

    private static QuotaObservedEvent CreateQuotaObservedEvent() => new()
    {
        SessionId = TestSessionId,
        Sequence = 300_000_000_009UL,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 7,
        SourceLine = 109,
        SourceTimestampUtc = NegSixOffset,
        PublishedAtUtc = PosFiveThirtyOffset,
        EventId = "evt-quota",
        Provider = AgentProviderId.Claude,
        AccountId = TestAccountId,
        Status = "warning",
        LimitingWindow = "5h",
        Utilization = 0.875,
        ResetsAtUtc = PosFiveThirtyOffset,
    };

    private static NoticeEvent CreateNoticeEvent() => new()
    {
        SessionId = TestSessionId,
        Sequence = 300_000_000_011UL,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 7,
        SourceLine = 111,
        SourceTimestampUtc = NegSixOffset,
        PublishedAtUtc = PosFiveThirtyOffset,
        EventId = "evt-notice",
        Level = "warning",
        Code = "cache.miss_on_resume",
        Message = "Prompt cache invalidated.",
        DataJson = "{\"reason\":\"ttl\"}",
    };

    private static SessionSnapshot CreateSessionSnapshot() => new()
    {
        SessionId = TestSessionId,
        Provider = AgentProviderId.Claude,
        RunId = TestRunId,
        AgentSlug = "implementer",
        AccountId = TestAccountId,
        State = SessionState.WaitingExternal,
        LastSequence = 123_456_789_012UL,
        JournalEpoch = "j2",
        WorkerEpoch = 3,
        AgentEpoch = 9,
        VendorSessionId = "vendor-snap-1",
        ActiveTurnId = "turn-7",
        CompletedTurns = 6,
        TotalInputTokens = 50_000,
        TotalOutputTokens = 15_000,
        TotalCacheReadTokens = 250_000,
        TotalCacheWriteTokens = 20_000,
        TotalSpentUsd = 42.987654321098765432m,
        LastCacheReadRatio = 0.78125,
        SleepReason = "quota",
        WakeAtUtc = PosFiveThirtyOffset,
        PendingInteractions = new Dictionary<string, PendingInteraction>(StringComparer.Ordinal) { ["int-1"] = CreatePendingInteraction() },
        AdmittedSendKeys = new HashSet<string>(StringComparer.Ordinal) { "send-key-1", "send-key-2" },
        LastDetail = "awaiting approval",
        UpdatedAtUtc = NegSixOffset,
        ParentSessionId = ParentSessionId,
        Depth = 2,
        ActiveProcess = new ProcessIdentity(9876, NegSixOffset.UtcTicks, 5432),
        LastProcessedSourceLine = 777UL,
        ConsecutiveProcessFailures = 1,
    };

    private static SessionSummary CreateSummary(string id, AgentProviderId provider, SessionState state, decimal spend, DateTimeOffset updatedAt) => new()
    {
        SessionId = new SessionId(id),
        Provider = provider,
        AgentSlug = "reviewer",
        State = state,
        CompletedTurns = 4,
        LastSequence = 88_000_000_001UL,
        TotalSpentUsd = spend,
        UpdatedAtUtc = updatedAt,
    };

    private static PendingInteraction CreatePendingInteraction() => new(
        "int-1", "approval", "Ship release?", "{\"version\":\"1.2.3\"}",
        [new("opt-a", "Approve", "Deploy to prod"), new("opt-b", "Hold")], NegSixOffset);

    private static TurnResult CreateTurnResult(TurnUsage usage) => new()
    {
        SessionId = TestSessionId,
        TurnId = "turn-99",
        SendKey = "send-key-99",
        Outcome = TurnOutcome.Yielded,
        ResponseText = "Waiting on human review.",
        StructuredOutputJson = "{\"status\":\"parked\"}",
        DurationMs = 9876,
        Usage = usage,
        PendingInteractions = [CreatePendingInteraction()],
    };

    [Test]
    public async Task Stage2_ContentDelta_TranscriptItem_TurnEvent_And_TurnResult_RoundTrip_Losslessly()
    {
        await VerifyStage2ContentDeltaRoundTripAsync().ConfigureAwait(false);
        await VerifyStage2TranscriptItemRoundTripAsync().ConfigureAwait(false);
        await VerifyStage2TurnEventRoundTripAndTagsAsync().ConfigureAwait(false);
        await VerifyStage2TurnResultRoundTripAsync().ConfigureAwait(false);
    }

    private static async Task VerifyStage2ContentDeltaRoundTripAsync()
    {
        ContentDeltaKind[] kinds = [ContentDeltaKind.Text, ContentDeltaKind.Thinking, ContentDeltaKind.ToolInputJson];
        string?[] parentIds = [null, string.Empty, "toolu_parent_🚀"];

        foreach (ContentDeltaKind kind in kinds)
        {
            foreach (string? parentId in parentIds)
            {
                ContentDeltaEvent expected = new()
                {
                    SessionId = TestSessionId,
                    Sequence = 0,
                    JournalEpoch = "j-s2",
                    WorkerEpoch = 1,
                    AgentEpoch = 2,
                    SourceLine = 10,
                    SourceTimestampUtc = NegSixOffset,
                    PublishedAtUtc = PosFiveThirtyOffset,
                    EventId = $"evt-delta-{kind}-{(parentId is null ? "null" : parentId.Length)}",
                    ItemId = "item-s2",
                    ByteOffset = 123,
                    DeltaText = "delta-text-✨",
                    Kind = kind,
                    ParentToolUseId = parentId,
                };

                ReadOnlyMemory<byte> bytes = Serializer.Serialize<AgentEvent>(expected);
                ContentDeltaEvent actual = (ContentDeltaEvent)Serializer.Deserialize<AgentEvent>(bytes.Span);
                await Assert.That(actual).IsEqualTo(expected);
                await Assert.That(actual.Kind).IsEqualTo(kind);
                await Assert.That(actual.ParentToolUseId).IsEqualTo(parentId);
            }
        }
    }

    private static async Task VerifyStage2TranscriptItemRoundTripAsync()
    {
        (string? ParentId, int? BlockIndex)[] cases =
        [
            (null, null),
            (string.Empty, 0),
            ("toolu_sub_1", 3),
            ("toolu_sub_2", -1),
        ];

        foreach ((string? parentId, int? blockIndex) in cases)
        {
            TranscriptItemEvent expected = new()
            {
                SessionId = TestSessionId,
                Sequence = 7,
                JournalEpoch = "j-s2",
                ItemId = "item-tx",
                Kind = "assistant_text",
                IsCompleted = true,
                Text = "hello",
                ParentToolUseId = parentId,
                BlockIndex = blockIndex,
                SourceTimestampUtc = NegSixOffset,
                PublishedAtUtc = PosFiveThirtyOffset,
                EventId = "evt-tx-s2",
            };

            ReadOnlyMemory<byte> bytes = Serializer.Serialize<AgentEvent>(expected);
            TranscriptItemEvent actual = (TranscriptItemEvent)Serializer.Deserialize<AgentEvent>(bytes.Span);
            await Assert.That(actual).IsEqualTo(expected);
            await Assert.That(actual.ParentToolUseId).IsEqualTo(parentId);
            await Assert.That(actual.BlockIndex).IsEqualTo(blockIndex);
        }
    }

    private static async Task VerifyStage2TurnEventRoundTripAndTagsAsync()
    {
        TurnEvent expected = CreateStage2TurnEventWithDiagnostics();

        ReadOnlyMemory<byte> bytes = Serializer.Serialize<AgentEvent>(expected);
        System.Buffers.ArrayBufferWriter<byte> writer = new();
        Serializer.Serialize<AgentEvent>(expected, writer);
        await Assert.That(writer.WrittenSpan.SequenceEqual(bytes.Span)).IsTrue();

        // Validate 2-byte varint tags for TurnPayloadProto field 20 (0xA2, 0x01) and field 21 (0xAA, 0x01), and reserved legacy fields absent.
        Dictionary<uint, string> seenTags = ReadTurnPayloadFieldTags(bytes.Span);
        await Assert.That(seenTags.ContainsKey(20)).IsTrue();
        await Assert.That(seenTags[20]).IsEqualTo(nameof(WireFormat.WireType.LengthDelimited));
        await Assert.That(bytes.Span.IndexOf((ReadOnlySpan<byte>)[0xA2, 0x01])).IsGreaterThanOrEqualTo(0);
        await Assert.That(seenTags.ContainsKey(21)).IsTrue();
        await Assert.That(seenTags[21]).IsEqualTo(nameof(WireFormat.WireType.LengthDelimited));
        await Assert.That(bytes.Span.IndexOf((ReadOnlySpan<byte>)[0xAA, 0x01])).IsGreaterThanOrEqualTo(0);
        await Assert.That(seenTags.ContainsKey(9)).IsFalse();
        for (uint reserved = 13; reserved <= 19; reserved++)
        {
            await Assert.That(seenTags.ContainsKey(reserved)).IsFalse();
        }

        TurnEvent actual = (TurnEvent)Serializer.Deserialize<AgentEvent>(bytes.Span);
        await AssertTurnEventExtendedFieldsAsync(actual, expected).ConfigureAwait(false);
        await VerifyTurnEventNullAndNegativeDiagnosticsAsync(expected, bytes.Length).ConfigureAwait(false);
    }

    private static TurnEvent CreateStage2TurnEventWithDiagnostics() => new()
    {
        SessionId = TestSessionId,
        Sequence = 19,
        JournalEpoch = "j-s2",
        TurnId = "turn-refusal-1",
        IsCompleted = true,
        PromptKey = "pk-1",
        Outcome = TurnOutcome.Refusal,
        StopReason = "refusal",
        DurationMs = 456,
        QuotaResetAtUtc = LaterPosOffset,
        StructuredOutputJson = """{"blocked":true}""",
        Errors = ["err-one", string.Empty, "err-three-🔥"],
        NumTurns = 0,
        DurationApiMs = 0,
        Model = "claude-sonnet-4-6",
        Diagnostics = new TurnDiagnostics
        {
            HttpStatusCode = 0,
            ErrorCode = "content_policy_violation",
            ErrorType = "invalid_request_error",
            ErrorOrigin = "upstream",
            Summary = "Safety refusal explanation",
            ProviderMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["raw_subtype"] = "error_refusal",
                ["terminal_reason"] = "safety_stop",
                ["safety_stops"] = "2",
            },
        },
        SourceTimestampUtc = NegSixOffset,
        PublishedAtUtc = PosFiveThirtyOffset,
        EventId = "evt-turn-s2",
    };

    private static async Task VerifyTurnEventNullAndNegativeDiagnosticsAsync(TurnEvent expected, int populatedLength)
    {
        TurnEvent withNull = expected with { Diagnostics = null };
        ReadOnlyMemory<byte> nullBytes = Serializer.Serialize<AgentEvent>(withNull);
        await Assert.That(ReadTurnPayloadFieldTags(nullBytes.Span).ContainsKey(20)).IsFalse();
        await Assert.That(nullBytes.Length).IsLessThan(populatedLength);
        TurnEvent actualNull = (TurnEvent)Serializer.Deserialize<AgentEvent>(nullBytes.Span);
        await Assert.That(actualNull.Diagnostics).IsNull();

        TurnEvent withNullModel = expected with { Model = null };
        ReadOnlyMemory<byte> nullModelBytes = Serializer.Serialize<AgentEvent>(withNullModel);
        await Assert.That(ReadTurnPayloadFieldTags(nullModelBytes.Span).ContainsKey(21)).IsFalse();
        await Assert.That(nullModelBytes.Length).IsLessThan(populatedLength);
        TurnEvent actualNullModel = (TurnEvent)Serializer.Deserialize<AgentEvent>(nullModelBytes.Span);
        await Assert.That(actualNullModel.Model).IsNull();

        TurnEvent withEmptyModel = expected with { Model = string.Empty };
        ReadOnlyMemory<byte> emptyModelBytes = Serializer.Serialize<AgentEvent>(withEmptyModel);
        await Assert.That(ReadTurnPayloadFieldTags(emptyModelBytes.Span).ContainsKey(21)).IsTrue();
        TurnEvent actualEmptyModel = (TurnEvent)Serializer.Deserialize<AgentEvent>(emptyModelBytes.Span);
        await Assert.That(actualEmptyModel.Model).IsEqualTo(string.Empty);

        TurnEvent withEmpty = expected with { Diagnostics = new TurnDiagnostics() };
        ReadOnlyMemory<byte> emptyBytes = Serializer.Serialize<AgentEvent>(withEmpty);
        await Assert.That(ReadTurnPayloadFieldTags(emptyBytes.Span).ContainsKey(20)).IsTrue();
        await Assert.That(emptyBytes.Length).IsGreaterThan(nullBytes.Length);
        await Assert.That(emptyBytes.Length).IsLessThan(populatedLength);
        TurnEvent actualEmpty = (TurnEvent)Serializer.Deserialize<AgentEvent>(emptyBytes.Span);
        await Assert.That(actualEmpty.Diagnostics).IsNotNull();
        await Assert.That(actualEmpty.Diagnostics!.HttpStatusCode).IsNull();
        await Assert.That(actualEmpty.Diagnostics.ProviderMetadata).IsNull();

        // Confirm negative optional int32 / int64 sign-extension round-trips cleanly.
        TurnEvent negatives = expected with
        {
            NumTurns = -1,
            DurationApiMs = -123456L,
            Diagnostics = expected.Diagnostics! with { HttpStatusCode = -2 },
        };
        TurnEvent actualNeg = (TurnEvent)Serializer.Deserialize<AgentEvent>(Serializer.Serialize<AgentEvent>(negatives).Span);
        await Assert.That(actualNeg.NumTurns).IsEqualTo(-1);
        await Assert.That(actualNeg.DurationApiMs).IsEqualTo(-123456L);
        await Assert.That(actualNeg.Diagnostics!.HttpStatusCode).IsEqualTo(-2);
    }

    private static async Task AssertTurnEventExtendedFieldsAsync(TurnEvent actual, TurnEvent expected)
    {
        await Assert.That(actual.Outcome).IsEqualTo(TurnOutcome.Refusal);
        await Assert.That(actual.Errors.SequenceEqual(expected.Errors, StringComparer.Ordinal)).IsTrue();
        await Assert.That(actual.NumTurns).IsEqualTo(expected.NumTurns);
        await Assert.That(actual.DurationApiMs).IsEqualTo(expected.DurationApiMs);
        await Assert.That(actual.Model).IsEqualTo(expected.Model);
        await AssertTurnDiagnosticsAsync(actual.Diagnostics, expected.Diagnostics).ConfigureAwait(false);
    }

    private static async Task AssertTurnDiagnosticsAsync(TurnDiagnostics? actual, TurnDiagnostics? expected)
    {
        if (expected is null)
        {
            await Assert.That(actual).IsNull();
            return;
        }

        await Assert.That(actual).IsNotNull();
        await Assert.That(actual!.HttpStatusCode).IsEqualTo(expected.HttpStatusCode);
        await Assert.That(actual.ErrorCode).IsEqualTo(expected.ErrorCode);
        await Assert.That(actual.ErrorType).IsEqualTo(expected.ErrorType);
        await Assert.That(actual.ErrorOrigin).IsEqualTo(expected.ErrorOrigin);
        await Assert.That(actual.Summary).IsEqualTo(expected.Summary);

        if (expected.ProviderMetadata is null)
        {
            await Assert.That(actual.ProviderMetadata).IsNull();
            return;
        }

        await Assert.That(actual.ProviderMetadata).IsNotNull();
        await Assert.That(actual.ProviderMetadata!.Count).IsEqualTo(expected.ProviderMetadata.Count);
        foreach (KeyValuePair<string, string> entry in expected.ProviderMetadata)
        {
            await Assert.That(actual.ProviderMetadata[entry.Key]).IsEqualTo(entry.Value);
        }
    }

    private static async Task VerifyStage2TurnResultRoundTripAsync()
    {
        TurnResult expected = new()
        {
            SessionId = TestSessionId,
            TurnId = "turn-res-s2",
            SendKey = "send-s2",
            Outcome = TurnOutcome.Refusal,
            ResponseText = "declined",
            StructuredOutputJson = """{"reason":"policy"}""",
            DurationMs = 789,
            Usage = new TurnUsage { InputTokens = 11, OutputTokens = 22, EstimatedCostUsd = 0.05m },
            PendingInteractions = [CreatePendingInteraction()],
            StopReason = "refusal",
            Errors = ["e1", string.Empty, "e2"],
            NumTurns = 0,
            DurationApiMs = 321,
            Model = "claude-opus-4-6",
            Diagnostics = new TurnDiagnostics
            {
                HttpStatusCode = 400,
                ErrorCode = "refused",
                ErrorType = "policy_error",
                ErrorOrigin = "model",
                Summary = "Final refusal detail",
                ProviderMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["raw_subtype"] = "error_refusal",
                    ["terminal_reason"] = "policy",
                    ["safety_stops"] = "1",
                },
            },
        };

        ReadOnlyMemory<byte> populatedBytes = Serializer.Serialize(expected);
        TurnResult actual = Serializer.Deserialize<TurnResult>(populatedBytes.Span);
        await Assert.That(actual.Outcome).IsEqualTo(TurnOutcome.Refusal);
        await Assert.That(actual.StopReason).IsEqualTo(expected.StopReason);
        await Assert.That(actual.Errors.SequenceEqual(expected.Errors, StringComparer.Ordinal)).IsTrue();
        await Assert.That(actual.NumTurns).IsEqualTo(expected.NumTurns);
        await Assert.That(actual.DurationApiMs).IsEqualTo(expected.DurationApiMs);
        await Assert.That(actual.Model).IsEqualTo(expected.Model);
        await AssertTurnDiagnosticsAsync(actual.Diagnostics, expected.Diagnostics).ConfigureAwait(false);

        ReadOnlyMemory<byte> nullBytes = Serializer.Serialize(expected with { Diagnostics = null });
        await Assert.That(nullBytes.Length).IsLessThan(populatedBytes.Length);
        TurnResult actualNull = Serializer.Deserialize<TurnResult>(nullBytes.Span);
        await Assert.That(actualNull.Diagnostics).IsNull();

        ReadOnlyMemory<byte> nullModelBytes = Serializer.Serialize(expected with { Model = null });
        await Assert.That(nullModelBytes.Length).IsLessThan(populatedBytes.Length);
        TurnResult actualNullModel = Serializer.Deserialize<TurnResult>(nullModelBytes.Span);
        await Assert.That(actualNullModel.Model).IsNull();

        TurnResult actualEmptyModel = Serializer.Deserialize<TurnResult>(Serializer.Serialize(expected with { Model = string.Empty }).Span);
        await Assert.That(actualEmptyModel.Model).IsEqualTo(string.Empty);
    }

    private static Dictionary<uint, string> ReadTurnPayloadFieldTags(ReadOnlySpan<byte> envelopeBytes)
    {
        Dictionary<uint, string> tags = [];
        CodedInputStream input = new(envelopeBytes.ToArray());
        while (input.ReadTag() is uint tag && tag != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) == 11)
            {
                ByteString payload = input.ReadBytes();
                CodedInputStream inner = new(payload.ToByteArray());
                while (inner.ReadTag() is uint innerTag && innerTag != 0)
                {
                    tags[(uint)WireFormat.GetTagFieldNumber(innerTag)] = WireFormat.GetTagWireType(innerTag).ToString();
                    inner.SkipLastField();
                }

                break;
            }

            input.SkipLastField();
        }

        return tags;
    }

    private static WorkerNodeInfo CreateWorkerNodeInfo() => new()
    {
        WorkerId = TestWorkerId,
        SupportedProviders = [AgentProviderId.Claude, AgentProviderId.Antigravity, AgentProviderId.Grok],
        PlacementTags = ["gpu", "us-west"],
        HostCapabilities = ["sandbox", "reattach"],
        MaxConcurrency = 16,
        ActiveSlots = 5,
        LastHeartbeatUtc = PosFiveThirtyOffset,
    };

    private static EffectWireEnvelope[] CreateAllSixEffectEnvelopes() =>
    [
        CreateEnvelopeBase("eff-1", EffectWireKind.SpawnAgent) with { SpawnAgent = new SpawnAgentWireEffect("coder", "implement", "Write code") },
        CreateEnvelopeBase("eff-2", EffectWireKind.EvaluateGate) with { EvaluateGate = new EvaluateGateWireEffect("unit-tests", "verify") },
        CreateEnvelopeBase("eff-3", EffectWireKind.ParkForHuman) with { ParkForHuman = new ParkForHumanWireEffect("Need approval", "deploy") },
        CreateEnvelopeBase("eff-4", EffectWireKind.Escalate) with { Escalate = new EscalateWireEffect("Budget hit", "review") },
        CreateEnvelopeBase("eff-5", EffectWireKind.CompleteRun) with { CompleteRun = new CompleteRunWireEffect("succeeded", "done") },
        CreateEnvelopeBase("eff-6", EffectWireKind.CustomWork) with { CustomWork = new CustomWorkWireEffect("acme.sync", "{\"id\":42}") },
    ];

    private static EffectWireEnvelope CreateEnvelopeBase(string effectId, EffectWireKind kind) => new()
    {
        EffectId = effectId,
        IdempotencyKey = string.Concat("idem-", effectId),
        RootRunId = TestRunId,
        PriorityLane = 2,
        RoutingMode = 1,
        PreferredWorkerId = TestWorkerId,
        PreferredAccountId = TestAccountId,
        RequiredProvider = AgentProviderId.Claude,
        FallbackProviders = [AgentProviderId.Antigravity, AgentProviderId.Grok],
        PlacementTags = ["region-west", "ssd"],
        RequiredHostCapabilities = ["docker"],
        MaxDeliver = 5,
        AckWaitMs = 45_000,
        CacheWarmUntilUtc = PosFiveThirtyOffset,
        Kind = kind,
    };
}
