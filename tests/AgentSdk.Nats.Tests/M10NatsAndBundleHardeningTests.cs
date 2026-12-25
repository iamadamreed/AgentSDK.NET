using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO.Compression;
using System.Text;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Holder;
using AgentSdk.Nats.Client;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Queue;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class M10NatsAndBundleHardeningTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task NatsCapabilityRegistry_Respects_Monotonic_Revisions_Across_Updates_And_Delete()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsCapabilityRegistry writer = new(conn, provisioner, subjects, serializer);
            NatsCapabilityRegistry reader = new(conn, new NatsFabricProvisioner(conn, options, subjects), subjects, serializer);
            await using (writer.ConfigureAwait(false))
            await using (reader.ConfigureAwait(false))
            {
                int changeCount = 0;
                reader.CapabilityChanged += (_, _) => Interlocked.Increment(ref changeCount);

                AgentPackage v1 = CreateAgent("rev-agent", "v1");
                AgentPackage v2 = CreateAgent("rev-agent", "v2");
                await writer.PublishAgentAsync(v1).ConfigureAwait(false);
                await writer.PublishAgentAsync(v2).ConfigureAwait(false);

                await reader.LoadAllAsync().ConfigureAwait(false);
                await Assert.That(reader.GetAgent("rev-agent")?.Description).IsEqualTo("v2");

                await reader.StartWatchingAsync().ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);
                await Assert.That(reader.GetAgent("rev-agent")?.Description).IsEqualTo("v2");

                await writer.DeleteAgentAsync("rev-agent").ConfigureAwait(false);
                await WaitUntilAsync(() => reader.GetAgent("rev-agent") is null, TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                await writer.PublishAgentAsync(CreateAgent("rev-agent", "v3")).ConfigureAwait(false);
                await WaitUntilAsync(() => string.Equals(reader.GetAgent("rev-agent")?.Description, "v3", StringComparison.Ordinal), TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);

                await Assert.That(Volatile.Read(ref changeCount)).IsGreaterThan(0);
            }
        }
    }

    [Test]
    public async Task NatsSessionJournal_ReadRangeAsync_Uses_DirectGet_Without_Leaking_Consumers_And_Skips_Gaps()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            FakeTimeProvider clock = new(BaseTime);
            NatsSessionJournal journal = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault(), clock);

            SessionId sid = new($"direct-{Guid.NewGuid():N}"[..14]);
            for (int i = 1; i <= 25; i++)
            {
                await journal.AppendAsync(CreateTurnEvent(sid, $"evt-{i}", i == 25), expectedLastSequence: (ulong)(i - 1))
                    .ConfigureAwait(false);
            }

            INatsJSStream stream = await provisioner.JetStream
                .GetStreamAsync(subjects.SessionEventStream(sid))
                .ConfigureAwait(false);
            _ = await stream.DeleteMessageAsync(new StreamMsgDeleteRequest { Seq = 5 }).ConfigureAwait(false);

            IReadOnlyList<AgentEvent> page1 = await journal.ReadRangeAsync(sid, afterSequence: 0, maxCount: 10).ConfigureAwait(false);
            IReadOnlyList<AgentEvent> all = await journal.ReadRangeAsync(sid, afterSequence: 0, maxCount: 100).ConfigureAwait(false);

            await Assert.That(page1.Count).IsEqualTo(10);
            await Assert.That(all.Count).IsEqualTo(24);
            await Assert.That(all.Any(static e => e.Sequence == 5)).IsFalse();

            List<string> consumers = [];
            await foreach (string name in stream.ListConsumerNamesAsync().ConfigureAwait(false))
            {
                consumers.Add(name);
            }

            await Assert.That(consumers.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task NatsAgentSession_StreamTurnAsync_Pages_Past_Thousand_Events()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider clock = new(BaseTime);
            NatsSessionJournal journal = new(conn, provisioner, subjects, serializer, clock);

            SessionId sid = new($"page-{Guid.NewGuid():N}"[..12]);
            const int totalEvents = 1250;
            for (int i = 1; i <= totalEvents; i++)
            {
                await journal.AppendAsync(CreateTurnEvent(sid, $"p-{i}", i == totalEvents), expectedLastSequence: (ulong)(i - 1))
                    .ConfigureAwait(false);
            }

            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(30));
            Task responder = RunFakeSendResponderAsync(conn, subjects.SessionOperationSubject(sid, "send"), sid, serializer, cts.Token);
            SessionSnapshot snapshot = CreateSnapshot(sid, workerEpoch: 1);
            NatsAgentSession session = new(
                conn,
                subjects,
                journal,
                serializer,
                snapshot,
                "client-page",
                clock,
                rpcTimeout: TimeSpan.FromSeconds(1));
            await using (session.ConfigureAwait(false))
            {
                List<AgentEvent> streamed = [];
                await foreach (AgentEvent evt in session.StreamTurnAsync(PromptInput.FromText("go"), ct: cts.Token).ConfigureAwait(false))
                {
                    streamed.Add(evt);
                }

                await cts.CancelAsync().ConfigureAwait(false);
                await AwaitQuietlyAsync(responder).ConfigureAwait(false);

                await Assert.That(streamed.Count).IsEqualTo(totalEvents);
                await Assert.That(streamed[0].Sequence).IsEqualTo(1UL);
                await Assert.That(streamed[^1].Sequence).IsEqualTo((ulong)totalEvents);
            }
        }
    }

    [Test]
    public async Task NatsSessionRegistry_Fences_Zombie_Workers_And_Advances_WorkerEpoch()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsSessionRegistry registry = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            SessionId sid = new($"fence-{Guid.NewGuid():N}"[..12]);
            SessionSnapshot epoch1 = CreateSnapshot(sid, workerEpoch: 1);

            (bool saved, ulong rev1) = await registry.TrySaveWithEpochFenceAsync(epoch1).ConfigureAwait(false);
            await Assert.That(saved).IsTrue();
            await Assert.That(rev1).IsGreaterThan(0UL);

            (bool advanced, SessionSnapshot? epoch2, ulong rev2) =
                await registry.TryAdvanceWorkerEpochAsync(sid, expectedWorkerEpoch: 1).ConfigureAwait(false);
            await Assert.That(advanced).IsTrue();
            await Assert.That(epoch2?.WorkerEpoch).IsEqualTo(2UL);
            await Assert.That(rev2).IsGreaterThan(rev1);

            (bool duplicateAdvance, _, _) =
                await registry.TryAdvanceWorkerEpochAsync(sid, expectedWorkerEpoch: 1).ConfigureAwait(false);
            await Assert.That(duplicateAdvance).IsFalse();

            (bool zombieSaved, _) = await registry
                .TrySaveWithEpochFenceAsync(epoch1 with { CompletedTurns = 99 })
                .ConfigureAwait(false);
            await Assert.That(zombieSaved).IsFalse();

            await Assert.That(async () => await registry.SaveAsync(epoch1 with { CompletedTurns = 42 }).ConfigureAwait(false))
                .Throws<SessionConflictException>();

            ulong rev3 = await registry.SaveWithEpochFenceAsync(epoch2! with { CompletedTurns = 3 }).ConfigureAwait(false);
            await Assert.That(rev3).IsGreaterThan(rev2);
            await Assert.That((await registry.GetAsync(sid).ConfigureAwait(false))?.CompletedTurns).IsEqualTo(3);
        }
    }

    [Test]
    public async Task NatsFabricProvisioner_Supports_Domain_ApiPrefix_And_LeafNode_ObjectStore_Scoping()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            NatsFabricOptions conflicting = new()
            {
                JetStreamDomain = "hub",
                JsApiPrefix = "$JS.custom.API",
            };
            await Assert.That(() => new NatsFabricProvisioner(conn, conflicting, new SubjectRegistry(conflicting)))
                .Throws<InvalidOperationException>();

            NatsFabricOptions domainOpts = new() { JetStreamDomain = "edge-eu" };
            NatsFabricProvisioner domainProvisioner = new(conn, domainOpts, new SubjectRegistry(domainOpts));
            await Assert.That(domainProvisioner.JetStream.Opts.Domain).IsEqualTo("edge-eu");
            await Assert.That(domainProvisioner.JetStream.Opts.Prefix).IsEqualTo("$JS.edge-eu.API");

            NatsFabricOptions prefixOpts = new() { JsApiPrefix = "$JS.custom.API" };
            NatsFabricProvisioner prefixProvisioner = new(conn, prefixOpts, new SubjectRegistry(prefixOpts));
            await Assert.That(prefixProvisioner.JetStream.Opts.ApiPrefix).IsEqualTo("$JS.custom.API");

            (_, SubjectRegistry subjects, NatsFabricProvisioner leafProvisioner) = NatsBrokerFixture.CreateIsolatedFabric(
                conn,
                opts => opts.LeafNodeId = "leaf-west-1");
            await Assert.That(leafProvisioner.EffectiveArtifactsBucket)
                .IsEqualTo($"{subjects.ArtifactsBucket}_leaf-west-1");
            await Assert.That(leafProvisioner.BuildArtifactsBucketSpec().Bucket)
                .IsEqualTo($"{subjects.ArtifactsBucket}_leaf-west-1");

            await leafProvisioner.ProvisionAsync().ConfigureAwait(false);
            NatsArtifactStore artifactStore = new(
                conn,
                leafProvisioner,
                subjects,
                NatsSerializerFactory.CreateDefault(),
                new FakeTimeProvider(BaseTime));
            _ = await artifactStore.WriteAsync("scope", "hello.txt", "text/plain", "leaf-data").ConfigureAwait(false);
            var entry = await artifactStore.ReadAsync("scope", "hello.txt").ConfigureAwait(false);
            await Assert.That(entry?.Content).IsEqualTo("leaf-data");
        }
    }

    [Test]
    public async Task NatsSerializerFactory_Decodes_Unknown_Discriminator_As_UnknownAgentEvent()
    {
        long observedUnknown = 0;
        using MeterListener listener = CreateUnknownEventListener(() => Interlocked.Increment(ref observedUnknown));

        byte[] unknownJson = Encoding.UTF8.GetBytes(
            """
            {"$type":"future_quantum_event_v9","sessionId":"sess-u1","sequence":42,"journalEpoch":"j9","workerEpoch":3,"agentEpoch":2,"sourceLine":11,"eventId":"evt-u1","quantumPayload":{"level":9}}
            """);

        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        AgentEvent decoded1 = serializer.Deserialize<AgentEvent>(unknownJson);
        AgentEvent decoded2 = NatsSerializerFactory.DeserializeAgentEventLenient(unknownJson);

        await Assert.That(decoded1).IsTypeOf<UnknownAgentEvent>();
        await Assert.That(decoded2).IsTypeOf<UnknownAgentEvent>();

        UnknownAgentEvent unknown = (UnknownAgentEvent)decoded1;
        await Assert.That(unknown.RawDiscriminator).IsEqualTo("future_quantum_event_v9");
        await Assert.That(unknown.RawPayloadJson).Contains("quantumPayload");
        await Assert.That(unknown.SessionId.Value).IsEqualTo("sess-u1");
        await Assert.That(unknown.Sequence).IsEqualTo(42UL);
        await Assert.That(unknown.EventId).IsEqualTo("evt-u1");
        await Assert.That(Volatile.Read(ref observedUnknown)).IsGreaterThanOrEqualTo(2L);
    }

    [Test]
    public async Task OnDemandBundleArchiveCache_Rejects_Case_Collisions_And_Evicts_By_Lru_And_Ttl()
    {
        string cacheRoot = Path.Combine(Path.GetTempPath(), $"agentsdk-m10-cache-{Guid.NewGuid():N}");
        try
        {
            NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
            NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
            await using (conn.ConfigureAwait(false))
            {
                (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
                await provisioner.ProvisionAsync().ConfigureAwait(false);

                FakeTimeProvider clock = new(BaseTime);
                NatsArtifactStore artifactStore = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault(), clock);
                OnDemandBundleArchiveCache cache = new(artifactStore, cacheRoot, timeProvider: clock)
                {
                    MaxCachedBundles = 2,
                    EntryTtl = TimeSpan.FromMinutes(10),
                };

                byte[] collidingZip = CreateZipArchive([
                    ("dir/SKILL.md", "upper"),
                    ("DIR/skill.md", "lower"),
                ]);
                string collidingHash = await artifactStore.PutArchiveAsync(collidingZip, "apfs-collision").ConfigureAwait(false);
                await Assert.That(async () => await cache.EnsureArchiveExtractedAsync(collidingHash).ConfigureAwait(false))
                    .Throws<InvalidOperationException>();
                await Assert.That(cache.IsCached(collidingHash)).IsFalse();

                await VerifyLruAndTtlEvictionAsync(artifactStore, cache, clock).ConfigureAwait(false);
            }
        }
        finally
        {
            if (Directory.Exists(cacheRoot))
            {
                Directory.Delete(cacheRoot, recursive: true);
            }
        }
    }

    [Test]
    public async Task AgentWorkerOptions_And_Di_Wire_OutOfProcess_Holder_And_Reconcile_Orphans()
    {
        AgentWorkerOptions defaultOptions = new();
        await Assert.That(defaultOptions.RequireOutOfProcessHolder).IsFalse();

        AgentWorkerOptions supervisedOptions = new() { EnableHolderSupervision = true };
        await Assert.That(supervisedOptions.RequireOutOfProcessHolder).IsTrue();

        ServiceCollection services = new();
        services.AddAgentWorker(static opts =>
        {
            opts.WorkerId = new WorkerId("worker-holder-test");
            opts.EnableHolderSupervision = true;
        });
        ServiceProvider sp = services.BuildServiceProvider();
        await using (sp.ConfigureAwait(false))
        {
            await Assert.That(sp.GetRequiredService<IProcessHost>()).IsTypeOf<HolderProcessHost>();
        }

        await VerifyStartupOrphanReconciliationAsync().ConfigureAwait(false);
    }

    private static async Task VerifyLruAndTtlEvictionAsync(
        NatsArtifactStore artifactStore,
        OnDemandBundleArchiveCache cache,
        FakeTimeProvider clock)
    {
        string hashA = await artifactStore.PutArchiveAsync(CreateZipArchive([("a.txt", "bundle-a")]), "a").ConfigureAwait(false);
        string hashB = await artifactStore.PutArchiveAsync(CreateZipArchive([("b.txt", "bundle-b")]), "b").ConfigureAwait(false);
        string hashC = await artifactStore.PutArchiveAsync(CreateZipArchive([("c.txt", "bundle-c")]), "c").ConfigureAwait(false);

        _ = await cache.EnsureArchiveExtractedAsync(hashA).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(10));
        _ = await cache.EnsureArchiveExtractedAsync(hashB).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(10));
        _ = await cache.EnsureArchiveExtractedAsync(hashA).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(10));
        _ = await cache.EnsureArchiveExtractedAsync(hashC).ConfigureAwait(false);

        await Assert.That(cache.IsCached(hashA)).IsTrue();
        await Assert.That(cache.IsCached(hashB)).IsFalse();
        await Assert.That(cache.IsCached(hashC)).IsTrue();

        clock.Advance(TimeSpan.FromMinutes(11));
        await Assert.That(cache.IsCached(hashA)).IsFalse();
        await Assert.That(cache.IsCached(hashC)).IsFalse();
        int expiredRemoved = await cache.EvictExpiredAndOverflowAsync().ConfigureAwait(false);
        await Assert.That(expiredRemoved).IsEqualTo(2);
    }

    private static async Task VerifyStartupOrphanReconciliationAsync()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            FakeTimeProvider clock = new(BaseTime);
            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            NatsSessionJournal journal = new(conn, provisioner, subjects, serializer, clock);
            NatsSessionRegistry sessionRegistry = new(conn, provisioner, subjects, serializer);
            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, serializer, clock);
            NatsCapabilityRegistry capabilityRegistry = new(conn, provisioner, subjects, serializer);
            NatsArtifactStore artifactStore = new(conn, provisioner, subjects, serializer, clock);
            NatsWorkQueue workQueue = new(conn, provisioner, subjects, workerRegistry, serializer, clock, options: options);
            await using (workQueue.ConfigureAwait(false))
            {
                SessionId activeSessionId = new($"live-{Guid.NewGuid():N}"[..12]);
                await sessionRegistry.SaveAsync(CreateSnapshot(activeSessionId, workerEpoch: 1)).ConfigureAwait(false);

                FakeReattachableProcessHost fakeHost = new(
                [
                    new OrphanProcessInfo(new SessionId("dead-1"), 1, new ProcessIdentity(1001, 10), BaseTime.AddMinutes(5), IsAlive: false),
                    new OrphanProcessInfo(new SessionId("expired-1"), 2, new ProcessIdentity(1002, 10), BaseTime.AddSeconds(-1), IsAlive: true),
                    new OrphanProcessInfo(activeSessionId, 3, new ProcessIdentity(1003, 10), BaseTime.AddMinutes(5), IsAlive: true),
                ]);

                AgentWorkerService worker = CreateTestWorker(
                    conn, provisioner, subjects, journal, sessionRegistry, workerRegistry,
                    capabilityRegistry, artifactStore, workQueue, serializer, fakeHost, clock);
                await using (worker.ConfigureAwait(false))
                {
                    await worker.StartAsync(CancellationToken.None).ConfigureAwait(false);
                    await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }

                await Assert.That(fakeHost.EnumerateCalls).IsEqualTo(1);
                await Assert.That(fakeHost.Reaped.Select(static r => r.SessionId.Value).ToArray())
                    .IsEquivalentTo(["dead-1", "expired-1"]);
            }
        }
    }

    private static AgentWorkerService CreateTestWorker(
        INatsConnection conn,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        NatsSessionJournal journal,
        NatsSessionRegistry sessionRegistry,
        NatsWorkerRegistry workerRegistry,
        NatsCapabilityRegistry capabilityRegistry,
        NatsArtifactStore artifactStore,
        NatsWorkQueue workQueue,
        IAgentSerializer serializer,
        IProcessHost processHost,
        TimeProvider clock) =>
        new(
            new AgentWorkerOptions
            {
                WorkerId = new WorkerId("reconcile-w1"),
                EnableSessionRpcServer = false,
                EnableWorkQueueConsumer = false,
            },
            conn,
            provisioner,
            subjects,
            journal,
            sessionRegistry,
            workerRegistry,
            capabilityRegistry,
            artifactStore,
            workQueue,
            serializer,
            drivers: [],
            processHost: processHost,
            timeProvider: clock);

    private static async Task RunFakeSendResponderAsync(
        NatsConnection conn,
        string subject,
        SessionId sid,
        IAgentSerializer serializer,
        CancellationToken ct)
    {
        INatsSub<byte[]> sub = await conn
            .SubscribeCoreAsync<byte[]>(subject, serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: ct)
            .ConfigureAwait(false);
        await using (sub.ConfigureAwait(false))
        {
            await foreach (NatsMsg<byte[]> msg in sub.Msgs.ReadAllAsync(ct).ConfigureAwait(false))
            {
                NatsSessionSendResponse reply = new(
                    new TurnResult
                    {
                        SessionId = sid,
                        TurnId = "turn-1",
                        SendKey = "send-1",
                        Outcome = TurnOutcome.Success,
                        ResponseText = "done",
                    },
                    Error: null);
                await msg.ReplyAsync(serializer.Serialize(reply).ToArray(), serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: ct)
                    .ConfigureAwait(false);
            }
        }
    }

    private static MeterListener CreateUnknownEventListener(Action onMeasurement)
    {
        MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(instrument.Name, AgentSdkDiagnostics.UnknownEventsMetricName, StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => onMeasurement());
        listener.Start();
        return listener;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(startTimestamp) < timeout)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25)).ConfigureAwait(false);
        }
    }

    private static async Task AwaitQuietlyAsync(Task task)
    {
        try
        {
#pragma warning disable VSTHRD003
            await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static AgentPackage CreateAgent(string slug, string description) => new()
    {
        Slug = slug,
        Version = "1.0.0",
        DisplayName = slug,
        Description = description,
        SystemPrompt = "test",
        Model = new ModelIntent(ModelTier.BalancedCoding),
        Tools = new ToolPolicySpec { Allowed = [ToolCapability.FileRead] },
    };

    private static TurnEvent CreateTurnEvent(SessionId sid, string eventId, bool completed) => new()
    {
        SessionId = sid,
        Sequence = 0,
        JournalEpoch = "j1",
        WorkerEpoch = 1,
        AgentEpoch = 1,
        SourceTimestampUtc = BaseTime,
        PublishedAtUtc = BaseTime,
        EventId = eventId,
        TurnId = "turn-1",
        IsCompleted = completed,
        Outcome = completed ? TurnOutcome.Success : TurnOutcome.Unspecified,
    };

    private static SessionSnapshot CreateSnapshot(SessionId sid, ulong workerEpoch) => new()
    {
        SessionId = sid,
        Provider = AgentProviderId.Claude,
        State = SessionState.WarmIdle,
        WorkerEpoch = workerEpoch,
        UpdatedAtUtc = BaseTime,
    };

    private static byte[] CreateZipArchive(IReadOnlyList<(string EntryName, string Content)> entries)
    {
        using MemoryStream ms = new();
        using (ZipArchive archive = new(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string entryName, string content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(entryName);
                using Stream entryStream = entry.Open();
                byte[] bytes = Encoding.UTF8.GetBytes(content);
                entryStream.Write(bytes, 0, bytes.Length);
            }
        }

        return ms.ToArray();
    }

    private sealed class FakeReattachableProcessHost(IReadOnlyList<OrphanProcessInfo> orphans) : IReattachableProcessHost
    {
        public int EnumerateCalls { get; private set; }

        public List<(SessionId SessionId, ulong AgentEpoch)> Reaped { get; } = [];

        public Task<IProcessHandle> LaunchAsync(ProcessLaunchRequest request, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IProcessHandle?> TryReattachAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default) =>
            Task.FromResult<IProcessHandle?>(null);

        public Task<ISupervisedProcessHandle?> TryReattachAsync(ProcessReattachRequest request, CancellationToken ct = default) =>
            Task.FromResult<ISupervisedProcessHandle?>(null);

        public Task<IReadOnlyList<OrphanProcessInfo>> EnumerateOrphansAsync(CancellationToken ct = default)
        {
            EnumerateCalls++;
            return Task.FromResult(orphans);
        }

        public Task<bool> ReapOrphanAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default)
        {
            Reaped.Add((sessionId, agentEpoch));
            return Task.FromResult(true);
        }
    }
}
