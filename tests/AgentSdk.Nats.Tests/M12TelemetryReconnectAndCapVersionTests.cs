using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Nats.Client;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Nats.Telemetry;
using Microsoft.Extensions.Time.Testing;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class M12TelemetryReconnectAndCapVersionTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task RecordInclusiveTokenUsage_Records_Inclusive_Input_With_Breakdown_And_Output()
    {
        string providerName = $"prov-{Guid.NewGuid():N}"[..12];
        List<(long Value, Dictionary<string, string> Tags)> samples = [];
        using MeterListener meterListener = CreateTokenUsageListener(providerName, samples);
        using ActivityListener activityListener = CreateAgentSdkActivityListener(out List<Activity> _);
        ActivitySource.AddActivityListener(activityListener);

        using Activity? activity = AgentSdkDiagnostics.StartLlmRequestActivity(
            providerName,
            attempt: 1,
            operationName: AgentSdkDiagnostics.LlmRequestSpanName);
        long inclusive = AgentSdkDiagnostics.RecordInclusiveTokenUsage(
            providerName,
            uncachedInputTokens: 100,
            outputTokens: 50,
            cacheReadTokens: 400,
            cacheWrite5mTokens: 60,
            cacheWrite1hTokens: 40,
            operationName: AgentSdkDiagnostics.LlmRequestSpanName,
            activity: activity);

        await Assert.That(inclusive).IsEqualTo(600L);
        await Assert.That(GetTokenTotal(samples, "input")).IsEqualTo(600L);
        await Assert.That(GetTokenTotal(samples, "output")).IsEqualTo(50L);
        await Assert.That(GetTokenTotal(samples, "cache_read")).IsEqualTo(400L);
        await Assert.That(GetTokenTotal(samples, "cache_write")).IsEqualTo(100L);

        await Assert.That(activity).IsNotNull();
        await Assert.That(activity!.GetTagItem(AgentSdkDiagnostics.InputTokensTag)).IsEqualTo(600L);
        await Assert.That(activity.GetTagItem(AgentSdkDiagnostics.OutputTokensTag)).IsEqualTo(50L);
        await Assert.That(activity.GetTagItem(AgentSdkDiagnostics.CacheReadTokensTag)).IsEqualTo(400L);
        await Assert.That(activity.GetTagItem(AgentSdkDiagnostics.CacheWriteTokensTag)).IsEqualTo(100L);
    }

    [Test]
    public async Task StartLlmRequestActivity_And_RecordLlmRetryEvent_Emit_Span_And_Retry_Event()
    {
        using ActivityListener listener = CreateAgentSdkActivityListener(out List<Activity> _);
        ActivitySource.AddActivityListener(listener);

        using Activity? activity = AgentSdkDiagnostics.StartLlmRequestActivity(
            providerName: "anthropic",
            attempt: 2,
            operationName: "llm_request",
            conversationId: "conv-m12",
            agentName: "reviewer");

        await Assert.That(activity).IsNotNull();
        await Assert.That(activity!.OperationName).IsEqualTo(AgentSdkDiagnostics.LlmRequestSpanName);
        await Assert.That(activity.Kind).IsEqualTo(ActivityKind.Client);
        await Assert.That(activity.GetTagItem(AgentSdkDiagnostics.ProviderNameTag)).IsEqualTo("anthropic");
        await Assert.That(activity.GetTagItem(AgentSdkDiagnostics.RequestAttemptTag)).IsEqualTo(2);
        await Assert.That(activity.GetTagItem(AgentSdkDiagnostics.ConversationIdTag)).IsEqualTo("conv-m12");
        await Assert.That(activity.GetTagItem(AgentSdkDiagnostics.AgentNameTag)).IsEqualTo("reviewer");

        AgentSdkDiagnostics.RecordLlmRetryEvent(activity, attempt: 2, reason: "rate_limited");
        ActivityEvent retryEvent = activity.Events.Single(
            static e => string.Equals(e.Name, AgentSdkDiagnostics.LlmRequestRetryEventName, StringComparison.Ordinal));
        await Assert.That(retryEvent.Tags.FirstOrDefault(
            static t => string.Equals(t.Key, AgentSdkDiagnostics.RequestAttemptTag, StringComparison.Ordinal)).Value)
            .IsEqualTo(2);
        await Assert.That(retryEvent.Tags.FirstOrDefault(
            static t => string.Equals(t.Key, AgentSdkDiagnostics.ErrorTypeTag, StringComparison.Ordinal)).Value)
            .IsEqualTo("rate_limited");
    }

    [Test]
    public async Task ApplyOtelChildEnvironment_Sets_TraceContext_And_Cumulative_Temporality()
    {
        using ActivityListener listener = CreateAgentSdkActivityListener(out List<Activity> _);
        ActivitySource.AddActivityListener(listener);

        Dictionary<string, string> inactiveEnv = new(StringComparer.Ordinal);
        Activity? saved = Activity.Current;
        Activity.Current = null;
        try
        {
            AgentSdkDiagnostics.ApplyOtelChildEnvironment(inactiveEnv, activity: null);
            await Assert.That(inactiveEnv.Count).IsEqualTo(0);

            using Activity? active = AgentSdkDiagnostics.StartLlmRequestActivity("anthropic");
            await Assert.That(active).IsNotNull();
            active!.TraceStateString = "vendor=m12";

            Dictionary<string, string> activeEnv = new(StringComparer.Ordinal);
            AgentSdkDiagnostics.ApplyOtelChildEnvironment(activeEnv, active);

            await Assert.That(activeEnv["TRACEPARENT"]).IsEqualTo(active.Id);
            await Assert.That(activeEnv["TRACESTATE"]).IsEqualTo("vendor=m12");
            await Assert.That(activeEnv[AgentSdkDiagnostics.OtelMetricsTemporalityEnvVar])
                .IsEqualTo(AgentSdkDiagnostics.CumulativeTemporalityValue);
        }
        finally
        {
            Activity.Current = saved;
        }
    }

    [Test]
    public async Task NatsTracePropagator_Inject_And_TryExtractContext_Preserves_TraceParent_And_TraceState()
    {
        using ActivityListener listener = CreateAgentSdkActivityListener(out List<Activity> _);
        ActivitySource.AddActivityListener(listener);

        using Activity? parent = AgentSdkDiagnostics.ActivitySource.StartActivity("m12.pub", ActivityKind.Producer);
        await Assert.That(parent).IsNotNull();
        parent!.TraceStateString = "sdk=agentsdk,stage=m12";

        NatsHeaders headers = new();
        NatsTracePropagator.Inject(parent, headers);

        bool extracted = NatsTracePropagator.TryExtractContext(headers, out ActivityContext ctx);
        await Assert.That(extracted).IsTrue();
        await Assert.That(ctx.TraceId).IsEqualTo(parent.TraceId);
        await Assert.That(ctx.SpanId).IsEqualTo(parent.SpanId);
        await Assert.That(ctx.TraceState).IsEqualTo("sdk=agentsdk,stage=m12");
    }

    [Test]
    public async Task SupervisedNatsSubscriptionLoop_Retries_Transient_Errors_Rehydrates_And_Tracks_Counters()
    {
        SupervisedNatsSubscriptionLoop loop = new(
            initialDelay: TimeSpan.FromMilliseconds(2),
            maxDelay: TimeSpan.FromMilliseconds(16),
            backoffMultiplier: 2.0,
            jitterFactor: 0.0);

        await Assert.That(loop.ComputeDelay(1)).IsEqualTo(TimeSpan.FromMilliseconds(2));
        await Assert.That(loop.ComputeDelay(2)).IsEqualTo(TimeSpan.FromMilliseconds(4));
        await Assert.That(loop.ComputeDelay(5)).IsEqualTo(TimeSpan.FromMilliseconds(16));

        int attempts = 0;
        List<TimeSpan> scheduledDelays = [];
        await loop.RunAsync(
            subscribeAndPump: _ =>
            {
                attempts++;
                if (attempts <= 2)
                {
                    throw new NatsException($"transient-{attempts}");
                }

                return Task.CompletedTask;
            },
            onRehydrate: _ => Task.CompletedTask,
            onRetryScheduled: (_, _, delay) => scheduledDelays.Add(delay)).ConfigureAwait(false);

        await Assert.That(attempts).IsEqualTo(3);
        await Assert.That(loop.FailureCount).IsEqualTo(2L);
        await Assert.That(loop.ReconnectCount).IsEqualTo(2L);
        await Assert.That(loop.RehydrateCount).IsEqualTo(2L);
        await Assert.That(loop.LastFailureAtUtc).IsNotNull();
        await Assert.That(loop.LastErrorMessage).IsEqualTo("transient-2");
        await Assert.That(scheduledDelays.Count).IsEqualTo(2);
        await Assert.That(scheduledDelays[1]).IsGreaterThanOrEqualTo(scheduledDelays[0]);
    }

    [Test]
    public async Task SupervisedNatsSubscriptionLoop_Honors_Cancellation_And_Does_Not_Retry_NonTransient_Errors()
    {
        SupervisedNatsSubscriptionLoop cancelLoop = new(
            initialDelay: TimeSpan.FromSeconds(5),
            maxDelay: TimeSpan.FromSeconds(10),
            jitterFactor: 0.0);

        using CancellationTokenSource cts = new();
        await cancelLoop.RunAsync(
            subscribeAndPump: async _ =>
            {
                await cts.CancelAsync().ConfigureAwait(false);
                throw new NatsException("disconnect");
            },
            ct: cts.Token).ConfigureAwait(false);

        await Assert.That(cancelLoop.FailureCount).IsEqualTo(0L);

        SupervisedNatsSubscriptionLoop nonTransientLoop = new(
            initialDelay: TimeSpan.FromMilliseconds(1),
            maxDelay: TimeSpan.FromMilliseconds(5),
            jitterFactor: 0.0);

        await Assert.ThrowsAsync<NatsJSApiException>(async () =>
            await nonTransientLoop.RunAsync(
                _ => throw new NatsJSApiException(new ApiError { Code = 400, Description = "bad config" }))
                .ConfigureAwait(false));

        await Assert.That(nonTransientLoop.FailureCount).IsEqualTo(0L);
        await Assert.That(nonTransientLoop.ReconnectCount).IsEqualTo(0L);
    }

    [Test]
    public async Task NatsAgentSession_Deduplicates_Live_Envelopes_While_Keeping_Volatile_Deltas()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider clock = new(BaseTime);
            NatsSessionJournal journal = new(conn, provisioner, subjects, serializer, clock);

            SessionId sid = new($"dedup-{Guid.NewGuid():N}"[..12]);
            string clientId = $"cli-{Guid.NewGuid():N}"[..10];
            SessionSnapshot snapshot = CreateSnapshot(sid);
            NatsAgentSession session = new(
                conn,
                subjects,
                journal,
                serializer,
                snapshot,
                clientId,
                clock,
                rpcTimeout: TimeSpan.FromSeconds(5));
            await using (session.ConfigureAwait(false))
            {
                List<AgentEvent> received = await StreamWithInjectedDuplicatesAsync(
                    conn,
                    subjects,
                    serializer,
                    session,
                    sid,
                    clientId).ConfigureAwait(false);

                await Assert.That(received.Count).IsEqualTo(5);
                await Assert.That(received[0].Sequence).IsEqualTo(1UL);
                await Assert.That(received[1].Sequence).IsEqualTo(2UL);
                ContentDeltaEvent? delta1 = received[2] as ContentDeltaEvent;
                ContentDeltaEvent? delta2 = received[3] as ContentDeltaEvent;
                await Assert.That(delta1).IsNotNull();
                await Assert.That(delta2).IsNotNull();
                await Assert.That(delta1!.DeltaText).IsEqualTo("chunk-1");
                await Assert.That(delta2!.DeltaText).IsEqualTo("chunk-2");
                await Assert.That(received[4].Sequence).IsEqualTo(3UL);
            }
        }
    }

    [Test]
    public async Task NatsImmutableCapabilityVersionStore_Enforces_Immutability_And_Rejects_Overwrite_Delete_Purge()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            NatsImmutableCapabilityVersionStore store = new(provisioner, subjects);

            byte[] payload = Encoding.UTF8.GetBytes("{\"name\":\"skill-alpha\",\"version\":\"1.0.0\"}");
            string digest = await store.PutAsync("skill", payload, "application/json").ConfigureAwait(false);
            string sameDigest = await store.PutAsync("skill", payload, "application/json").ConfigureAwait(false);
            await Assert.That(sameDigest).IsEqualTo(digest);

            StreamInfo? info = await store.GetStreamInfoAsync().ConfigureAwait(false);
            await Assert.That(info).IsNotNull();
            await Assert.That(info!.Config.MaxMsgsPerSubject).IsEqualTo(1L);
            await Assert.That(info.Config.DiscardNewPerSubject).IsTrue();
            await Assert.That(info.Config.DenyDelete).IsTrue();
            await Assert.That(info.Config.DenyPurge).IsTrue();

            byte[]? loaded = await store.GetAsync("skill", digest).ConfigureAwait(false);
            await Assert.That(loaded).IsNotNull();
            await Assert.That(Encoding.UTF8.GetString(loaded!)).IsEqualTo(Encoding.UTF8.GetString(payload));
            await Assert.That(await store.ExistsAsync("skill", digest).ConfigureAwait(false)).IsTrue();

            await VerifyBrokerRejectsMutationAsync(provisioner, store, digest, payload).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task ValidateStreamInfo_Reports_Healthy_And_Detects_Inactive_Lag_And_Error()
    {
        StreamInfo healthy = new()
        {
            Config = new StreamConfig { Name = "AG_EVENTS" },
            Mirror = new StreamSourceInfo { Name = "HUB_EVENTS", Active = TimeSpan.FromSeconds(1), Lag = 0 },
            Sources = [new StreamSourceInfo { Name = "LEAF_A", Active = TimeSpan.FromSeconds(2), Lag = 2 }],
        };
        TopologyHealthReport healthyReport = NatsTopologyHealthValidator.ValidateStreamInfo(
            healthy,
            maxLag: 5,
            maxInactiveDuration: TimeSpan.FromSeconds(30),
            requireReplication: true);
        await Assert.That(healthyReport.IsHealthy).IsTrue();
        await Assert.That(healthyReport.CheckedSources).IsEqualTo(2);
        await Assert.That(healthyReport.MaxObservedLag).IsEqualTo(2L);

        StreamInfo degraded = new()
        {
            Config = new StreamConfig { Name = "AG_EVENTS" },
            Mirror = new StreamSourceInfo { Name = "HUB_EVENTS", Active = null, Lag = 0 },
            Sources =
            [
                new StreamSourceInfo { Name = "LEAF_A", Active = TimeSpan.FromMinutes(2), Lag = 10 },
                new StreamSourceInfo
                {
                    Name = "LEAF_B",
                    Active = TimeSpan.FromSeconds(1),
                    Lag = 0,
                    Error = new ApiError { Code = 503, Description = "upstream offline" },
                },
            ],
        };
        TopologyHealthReport degradedReport = NatsTopologyHealthValidator.ValidateStreamInfo(
            degraded,
            maxLag: 5,
            maxInactiveDuration: TimeSpan.FromSeconds(30));
        await Assert.That(degradedReport.IsHealthy).IsFalse();
        await Assert.That(degradedReport.Issues.Count).IsEqualTo(4);
    }

    [Test]
    public async Task ValidateServerConfig_Enforces_Durable_Guardrails_And_Quoted_Durations()
    {
        const string validConfig = """
            # compression: s2
            server_name: "edge-worker"
            compression: off
            write_deadline: "120s"
            ping_interval: "15s"
            jetstream {
                sync_interval: always
            }
            """;
        TopologyHealthReport validReport = NatsTopologyHealthValidator.ValidateServerConfig(validConfig);
        await Assert.That(validReport.IsHealthy).IsTrue();

        const string invalidConfig = """
            compression: s2
            write_deadline: 120s
            ping_interval: 15s
            jetstream {
                sync_interval: 2m
            }
            """;
        TopologyHealthReport invalidReport = NatsTopologyHealthValidator.ValidateServerConfig(invalidConfig);
        await Assert.That(invalidReport.IsHealthy).IsFalse();
        await Assert.That(invalidReport.Issues.Count).IsGreaterThanOrEqualTo(4);

        const string shortDeadlineConfig = """
            compression: off
            write_deadline: "30s"
            sync_interval: always
            """;
        TopologyHealthReport shortReport = NatsTopologyHealthValidator.ValidateServerConfig(shortDeadlineConfig);
        await Assert.That(shortReport.IsHealthy).IsFalse();

        TopologyHealthReport emptyReport = NatsTopologyHealthValidator.ValidateServerConfig(string.Empty);
        await Assert.That(emptyReport.IsHealthy).IsFalse();
    }

    private static async Task<List<AgentEvent>> StreamWithInjectedDuplicatesAsync(
        INatsConnection conn,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        NatsAgentSession session,
        SessionId sid,
        string clientId)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
        TaskCompletionSource responderReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource sendArrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource allowReply = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Task responder = RunDelayedSendResponderAsync(
            conn,
            subjects.SessionOperationSubject(sid, "send"),
            sid,
            serializer,
            responderReady,
            sendArrived,
            allowReply,
            cts.Token);

        await responderReady.Task.WaitAsync(cts.Token).ConfigureAwait(false);

        List<AgentEvent> received = [];
        Task consumer = Task.Run(
            async () =>
            {
                await foreach (AgentEvent evt in session
                    .StreamTurnAsync(PromptInput.FromText("go"), ct: cts.Token)
                    .ConfigureAwait(false))
                {
                    received.Add(evt);
                }
            },
            cts.Token);

        await sendArrived.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        await PublishDuplicateTestSequenceAsync(conn, serializer, subjects.ClientLiveSubject(clientId), sid, cts.Token)
            .ConfigureAwait(false);

        allowReply.TrySetResult();
        await Task.WhenAll(responder, consumer).ConfigureAwait(false);
        return received;
    }

    private static Task RunDelayedSendResponderAsync(
        INatsConnection conn,
        string sendSubject,
        SessionId sid,
        IAgentSerializer serializer,
        TaskCompletionSource responderReady,
        TaskCompletionSource sendArrived,
        TaskCompletionSource allowReply,
        CancellationToken ct) =>
        Task.Run(
            async () =>
            {
                INatsSub<byte[]> sub = await conn
                    .SubscribeCoreAsync<byte[]>(sendSubject, serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: ct)
                    .ConfigureAwait(false);
                await using (sub.ConfigureAwait(false))
                {
                    await conn.PingAsync(ct).ConfigureAwait(false);
                    responderReady.TrySetResult();
                    await foreach (NatsMsg<byte[]> msg in sub.Msgs.ReadAllAsync(ct).ConfigureAwait(false))
                    {
                        sendArrived.TrySetResult();
                        await allowReply.Task.WaitAsync(ct).ConfigureAwait(false);
                        NatsSessionSendResponse reply = new(
                            new TurnResult
                            {
                                SessionId = sid,
                                TurnId = "turn-1",
                                SendKey = "send-1",
                                Outcome = TurnOutcome.Success,
                                ResponseText = "ok",
                            },
                            Error: null);
                        await msg.ReplyAsync(
                            serializer.Serialize(reply).ToArray(),
                            serializer: NatsRawSerializer<byte[]>.Default,
                            cancellationToken: ct).ConfigureAwait(false);
                        break;
                    }
                }
            },
            ct);

    private static async Task PublishDuplicateTestSequenceAsync(
        INatsConnection conn,
        IAgentSerializer serializer,
        string liveSubject,
        SessionId sid,
        CancellationToken ct)
    {
        await PublishLiveEnvelopeAsync(conn, serializer, liveSubject, sid, CreateTurnEvent(sid, "t-1", 1)).ConfigureAwait(false);
        await PublishLiveEnvelopeAsync(conn, serializer, liveSubject, sid, CreateTurnEvent(sid, "t-2", 2)).ConfigureAwait(false);
        await PublishLiveEnvelopeAsync(conn, serializer, liveSubject, sid, CreateTurnEvent(sid, "t-2-dup", 2)).ConfigureAwait(false);
        await PublishLiveEnvelopeAsync(conn, serializer, liveSubject, sid, CreateTurnEvent(sid, "t-1-reg", 1)).ConfigureAwait(false);
        await PublishLiveEnvelopeAsync(conn, serializer, liveSubject, sid, CreateDeltaEvent(sid, "d-1", "chunk-1"), "msg-d1").ConfigureAwait(false);
        await PublishLiveEnvelopeAsync(conn, serializer, liveSubject, sid, CreateDeltaEvent(sid, "d-1-dup", "chunk-1-dup"), "msg-d1").ConfigureAwait(false);
        await PublishLiveEnvelopeAsync(conn, serializer, liveSubject, sid, CreateDeltaEvent(sid, "d-2", "chunk-2"), "msg-d2").ConfigureAwait(false);
        await PublishLiveEnvelopeAsync(conn, serializer, liveSubject, sid, CreateTurnEvent(sid, "t-3", 3)).ConfigureAwait(false);
        await conn.PingAsync(ct).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
    }

    private static async Task VerifyBrokerRejectsMutationAsync(
        NatsFabricProvisioner provisioner,
        NatsImmutableCapabilityVersionStore store,
        string digest,
        byte[] originalPayload)
    {
        string subject = store.BuildVersionSubject("skill", digest);
        byte[] tampered = Encoding.UTF8.GetBytes("{\"name\":\"skill-alpha\",\"version\":\"9.9.9-tampered\"}");

        bool overwriteRejected = false;
        try
        {
            PubAckResponse ack = await provisioner.JetStream
                .PublishAsync(
                    subject,
                    tampered,
                    NatsRawSerializer<byte[]>.Default,
                    new NatsJSPubOpts { MsgId = "different-msg-id" })
                .ConfigureAwait(false);
            overwriteRejected = ack.Error is not null;
        }
        catch (NatsJSApiException)
        {
            overwriteRejected = true;
        }

        await Assert.That(overwriteRejected).IsTrue();

        INatsJSStream stream = await provisioner.JetStream.GetStreamAsync(store.StreamName).ConfigureAwait(false);
        await Assert.ThrowsAsync<NatsJSApiException>(async () =>
            await stream.DeleteMessageAsync(new StreamMsgDeleteRequest { Seq = 1 }).ConfigureAwait(false));

        await Assert.ThrowsAsync<NatsJSApiException>(async () =>
            await stream.PurgeAsync(new StreamPurgeRequest()).ConfigureAwait(false));

        byte[]? intact = await store.GetAsync("skill", digest).ConfigureAwait(false);
        await Assert.That(intact).IsNotNull();
        await Assert.That(Encoding.UTF8.GetString(intact!)).IsEqualTo(Encoding.UTF8.GetString(originalPayload));
    }

    private static async Task PublishLiveEnvelopeAsync(
        INatsConnection conn,
        IAgentSerializer serializer,
        string liveSubject,
        SessionId sid,
        AgentEvent evt,
        string? msgId = null)
    {
        string kind = evt is ContentDeltaEvent ? "delta" : "turn";
        NatsClientLiveEnvelope envelope = new(sid.Value, kind, serializer.Serialize(evt).ToArray());
        byte[] bytes = serializer.Serialize(envelope).ToArray();
        NatsHeaders headers = NatsContentHeaders.Create(serializer, msgId);
        await conn.PublishAsync(liveSubject, bytes, headers, serializer: NatsRawSerializer<byte[]>.Default)
            .ConfigureAwait(false);
    }

    private static TurnEvent CreateTurnEvent(SessionId sid, string eventId, ulong sequence) => new()
    {
        SessionId = sid,
        Sequence = sequence,
        JournalEpoch = "j1",
        WorkerEpoch = 1,
        AgentEpoch = 1,
        SourceTimestampUtc = BaseTime,
        PublishedAtUtc = BaseTime,
        EventId = eventId,
        TurnId = "turn-1",
        IsCompleted = false,
        Outcome = TurnOutcome.Unspecified,
    };

    private static ContentDeltaEvent CreateDeltaEvent(SessionId sid, string eventId, string text) => new()
    {
        SessionId = sid,
        Sequence = 0,
        JournalEpoch = "j1",
        WorkerEpoch = 1,
        AgentEpoch = 1,
        SourceTimestampUtc = BaseTime,
        PublishedAtUtc = BaseTime,
        EventId = eventId,
        ItemId = "item-1",
        ByteOffset = 0,
        DeltaText = text,
    };

    private static SessionSnapshot CreateSnapshot(SessionId sid) => new()
    {
        SessionId = sid,
        Provider = AgentProviderId.Claude,
        State = SessionState.WarmIdle,
        WorkerEpoch = 1,
        UpdatedAtUtc = BaseTime,
    };

    private static ActivityListener CreateAgentSdkActivityListener(out List<Activity> recorded)
    {
        List<Activity> list = [];
        recorded = list;
        return new ActivityListener
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, AgentSdkDiagnostics.InstrumentationName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => list.Add(a),
        };
    }

    private static MeterListener CreateTokenUsageListener(
        string providerName,
        List<(long Value, Dictionary<string, string> Tags)> samples)
    {
        MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(instrument.Name, AgentSdkDiagnostics.TokenUsageMetricName, StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            Dictionary<string, string> tagMap = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                tagMap[tag.Key] = tag.Value?.ToString() ?? string.Empty;
            }

            if (tagMap.TryGetValue(AgentSdkDiagnostics.ProviderNameTag, out string? recordedProvider)
                && string.Equals(recordedProvider, providerName, StringComparison.Ordinal))
            {
                lock (samples)
                {
                    samples.Add((measurement, tagMap));
                }
            }
        });
        listener.Start();
        return listener;
    }

    private static long GetTokenTotal(
        List<(long Value, Dictionary<string, string> Tags)> samples,
        string tokenType)
    {
        lock (samples)
        {
            return samples
                .Where(s => s.Tags.TryGetValue(AgentSdkDiagnostics.TokenTypeTag, out string? t)
                    && string.Equals(t, tokenType, StringComparison.Ordinal))
                .Sum(static s => s.Value);
        }
    }
}
