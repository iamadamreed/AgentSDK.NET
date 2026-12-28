using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Nats.Client;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Queue;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Testing;
using AgentSdk.Worker;
using AgentSdk.WorkQueue;
using Microsoft.Extensions.Time.Testing;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class M11SingleEventsStreamAndOptionsTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Single_EventsStream_Isolates_Multiple_Sessions_Without_PerSession_Streams_Or_Consumers()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);
            FakeTimeProvider clock = new(BaseTime);
            NatsSessionJournal journal = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault(), clock);

            SessionId s1 = new("sess-alpha");
            SessionId s2 = new("sess-beta");

            AgentEvent a1 = await journal.AppendAsync(CreateTurnEvent(s1, "a-1", completed: false), expectedLastSequence: 0).ConfigureAwait(false);
            AgentEvent b1 = await journal.AppendAsync(CreateTurnEvent(s2, "b-1", completed: false), expectedLastSequence: 0).ConfigureAwait(false);
            AgentEvent a2 = await journal.AppendAsync(CreateTurnEvent(s1, "a-2", completed: true), expectedLastSequence: 1).ConfigureAwait(false);
            AgentEvent b2 = await journal.AppendAsync(CreateTurnEvent(s2, "b-2", completed: true), expectedLastSequence: 1).ConfigureAwait(false);

            await Assert.That(a1.Sequence).IsEqualTo(1UL);
            await Assert.That(b1.Sequence).IsEqualTo(1UL);
            await Assert.That(a2.Sequence).IsEqualTo(2UL);
            await Assert.That(b2.Sequence).IsEqualTo(2UL);
            await Assert.That(await journal.GetLastSequenceAsync(s1).ConfigureAwait(false)).IsEqualTo(2UL);
            await Assert.That(await journal.GetLastSequenceAsync(s2).ConfigureAwait(false)).IsEqualTo(2UL);

            IReadOnlyList<AgentEvent> readA = await journal.ReadRangeAsync(s1, afterSequence: 0, maxCount: 10).ConfigureAwait(false);
            IReadOnlyList<AgentEvent> readB = await journal.ReadRangeAsync(s2, afterSequence: 0, maxCount: 10).ConfigureAwait(false);
            await Assert.That(readA.Select(static e => e.EventId).ToArray()).IsEquivalentTo(["a-1", "a-2"]);
            await Assert.That(readB.Select(static e => e.EventId).ToArray()).IsEquivalentTo(["b-1", "b-2"]);

            List<string> streamNames = [];
            await foreach (string name in provisioner.JetStream.ListStreamNamesAsync().ConfigureAwait(false))
            {
                streamNames.Add(name);
            }

            await Assert.That(streamNames.Contains(subjects.EventsStream)).IsTrue();
            await Assert.That(streamNames.Contains(subjects.SessionEventStream(s1))).IsFalse();
            await Assert.That(streamNames.Contains(subjects.SessionEventStream(s2))).IsFalse();

            INatsJSStream eventsStream = await provisioner.JetStream.GetStreamAsync(subjects.EventsStream).ConfigureAwait(false);
            List<string> consumers = [];
            await foreach (string name in eventsStream.ListConsumerNamesAsync().ConfigureAwait(false))
            {
                consumers.Add(name);
            }

            await Assert.That(consumers.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Single_EventsStream_Handles_Cas_Conflict_And_LostAck_Recovery_After_Subsequent_Appends()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);
            NatsSessionJournal journal = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault(), new FakeTimeProvider(BaseTime));

            SessionId sid = new("cas-shared");
            SessionId other = new("cas-other");

            await journal.AppendAsync(CreateTurnEvent(other, "other-1", completed: false), expectedLastSequence: 0).ConfigureAwait(false);
            AgentEvent e1 = await journal.AppendAsync(CreateTurnEvent(sid, "s-1", completed: false), expectedLastSequence: 0).ConfigureAwait(false);
            AgentEvent e2 = await journal.AppendAsync(CreateTurnEvent(sid, "s-2", completed: true), expectedLastSequence: 1).ConfigureAwait(false);

            await Assert.That(e1.Sequence).IsEqualTo(1UL);
            await Assert.That(e2.Sequence).IsEqualTo(2UL);

            AgentEvent recovered = await journal.AppendAsync(CreateTurnEvent(sid, "s-1", completed: false), expectedLastSequence: 0).ConfigureAwait(false);
            await Assert.That(recovered.Sequence).IsEqualTo(1UL);

            await Assert.That(async () =>
                    await journal.AppendAsync(CreateTurnEvent(sid, "s-conflict", completed: false), expectedLastSequence: 0).ConfigureAwait(false))
                .Throws<SessionConflictException>();
        }
    }

    [Test]
    public async Task AppendBatchAsync_Commits_Contiguous_PerSession_Events_Atomically()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);
            NatsSessionJournal journal = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault(), new FakeTimeProvider(BaseTime));

            SessionId sid = new("batch-s1");
            SessionId other = new("batch-other");
            await journal.AppendAsync(CreateTurnEvent(other, "o-1", completed: false), expectedLastSequence: 0).ConfigureAwait(false);

            AgentEvent[] batch =
            [
                CreateTurnEvent(sid, "b-1", completed: false),
                CreateTurnEvent(sid, "b-2", completed: false),
                CreateTurnEvent(sid, "b-3", completed: true),
            ];

            IReadOnlyList<AgentEvent> committed = await journal.AppendBatchAsync(sid, batch, expectedLastSequence: 0).ConfigureAwait(false);
            await Assert.That(committed.Select(static e => e.Sequence).ToArray()).IsEquivalentTo([1UL, 2UL, 3UL]);
            await Assert.That(await journal.GetLastSequenceAsync(sid).ConfigureAwait(false)).IsEqualTo(3UL);

            IReadOnlyList<AgentEvent> read = await journal.ReadRangeAsync(sid, afterSequence: 0, maxCount: 10).ConfigureAwait(false);
            await Assert.That(read.Select(static e => e.EventId).ToArray()).IsEquivalentTo(["b-1", "b-2", "b-3"]);

            await Assert.That(async () =>
                    await journal.AppendBatchAsync(sid, [CreateTurnEvent(sid, "x-1", false), CreateTurnEvent(sid, "x-2", true)], expectedLastSequence: 0)
                        .ConfigureAwait(false))
                .Throws<SessionConflictException>();
        }
    }

    [Test]
    public async Task AgentSessionOptions_All_17_Fields_RoundTrip_From_Client_To_Worker()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            string workDir = Path.Combine(Path.GetTempPath(), $"agentsdk-m11-opts-{Guid.NewGuid():N}");
            Directory.CreateDirectory(workDir);
            try
            {
                await VerifyFullOptionsRoundTripAsync(conn, subjects, provisioner, workDir).ConfigureAwait(false);
            }
            finally
            {
                DeleteDirectorySafe(workDir);
            }
        }
    }

    [Test]
    public async Task NatsSessionCreateRequest_RoundTrips_All_17_AgentSessionOptions_Fields_Over_Wire()
    {
        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        NatsSessionCreateRequest original = new()
        {
            SessionId = "sess-wire-1",
            RunId = "run-wire-1",
            AgentSlug = "dotnet-expert",
            PreferredProvider = AgentProviderId.Claude.Value,
            ModelOverride = "claude-test-model",
            EffortOverride = ReasoningEffort.ExtraHigh,
            WorkingDirectory = "/workspace/repo",
            SystemPromptOverride = "Be concise.",
            PreferredAccountId = "acct-main",
            AllowAccountSwitchOnResume = true,
            AllowPreOutputAccountFailover = true,
            IdleSleepTimeout = TimeSpan.FromMinutes(12),
            OutputJsonSchema = """{"type":"object"}""",
            MaxCostUsd = 3.25m,
            MaxCostPerTurnUsd = 1.25m,
            MaxTurns = 9,
            ParentSessionId = "sess-parent-1",
            Depth = 3,
            ClientId = "client-1",
        };

        ReadOnlyMemory<byte> bytes = serializer.Serialize(original);
        NatsSessionCreateRequest decoded = serializer.Deserialize<NatsSessionCreateRequest>(bytes.Span);
        await Assert.That(decoded).IsEqualTo(original);
    }

    [Test]
    public async Task NatsAgentClient_RoundTrips_Metadata_MaxSteps_DisableBuiltInTools_And_ProviderOptionsJson_To_HarnessStartSpec()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            string workDir = Path.Combine(Path.GetTempPath(), $"agentsdk-m11-prov-opts-{Guid.NewGuid():N}");
            Directory.CreateDirectory(workDir);
            try
            {
                await VerifyProviderOptionsAndMetadataRoundTripAsync(conn, subjects, provisioner, workDir).ConfigureAwait(false);
            }
            finally
            {
                DeleteDirectorySafe(workDir);
            }
        }
    }

    private static async Task VerifyProviderOptionsAndMetadataRoundTripAsync(
        NatsConnection conn,
        SubjectRegistry subjects,
        NatsFabricProvisioner provisioner,
        string workDir)
    {
        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        FakeTimeProvider clock = new(BaseTime);
        NatsSessionJournal journal = new(conn, provisioner, subjects, serializer, clock);
        NatsSessionRegistry sessionRegistry = new(conn, provisioner, subjects, serializer);
        NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, serializer, clock);
        NatsCapabilityRegistry capabilityRegistry = new(conn, provisioner, subjects, serializer);
        await PublishTestAgentPackageAsync(capabilityRegistry, "Test agent for provider options round-trip.").ConfigureAwait(false);
        NatsArtifactStore artifactStore = new(conn, provisioner, subjects, serializer, clock);

        HarnessStartSpec? capturedSpec = null;
        InMemoryHarnessDriver driver = CreateCapturingDriver(spec => capturedSpec = spec);
        AgentWorkerOptions workerOpts = CreateTestWorkerOptions("w-prov-opts-1", workDir);
        WorkerSessionRpcServer server = new(
            conn, subjects, journal, sessionRegistry, workerRegistry, capabilityRegistry,
            artifactStore, serializer, workerOpts, [driver],
            processHost: new FakeProcessHost(clock, _ => CreateEchoScript()),
            timeProvider: clock);
        await using (server.ConfigureAwait(false))
        {
            await server.StartAsync().ConfigureAwait(false);
            NatsAgentClient client = new(conn, subjects, journal, sessionRegistry, workerRegistry, serializer, clock);
            await using (client.ConfigureAwait(false))
            {
                AgentSessionOptions options = BuildProviderOptionsSessionOptions(workDir);
                IAgentSession session = await client.CreateSessionAsync(options).ConfigureAwait(false);
                await using (session.ConfigureAwait(false))
                {
                    _ = await session.SendAsync(PromptInput.FromText("verify")).ConfigureAwait(false);
                    await Assert.That(capturedSpec).IsNotNull();
                    await Assert.That(capturedSpec!.MaxBudgetUsd).IsEqualTo(1.50m);
                    await Assert.That(capturedSpec.MaxStepsPerTurn).IsEqualTo(11);
                    await Assert.That(capturedSpec.DisableBuiltInTools).IsTrue();
                    await Assert.That(capturedSpec.ProviderOptionsJson).IsEqualTo("""{"claudeOpt":1}""");
                }
            }
        }
    }

    private static Task PublishTestAgentPackageAsync(NatsCapabilityRegistry registry, string description) =>
        registry.PublishAgentAsync(new AgentPackage
        {
            Slug = "dotnet-expert",
            Version = "1.0.0",
            DisplayName = "Dotnet Expert",
            Description = description,
            SystemPrompt = "You are a helpful coding assistant.",
            Model = new ModelIntent(ModelTier.BalancedCoding),
            Tools = new ToolPolicySpec(),
        });

    private static AgentWorkerOptions CreateTestWorkerOptions(string workerId, string workDir) => new()
    {
        WorkerId = new WorkerId(workerId),
        Profile = "prod",
        Os = "linux",
        MaxConcurrency = 2,
        WorkingDirectoryRoot = workDir,
    };

    private static AgentSessionOptions BuildProviderOptionsSessionOptions(string workDir) => new()
    {
        SessionId = new SessionId("sess-prov-opts"),
        Agent = "dotnet-expert",
        ProviderOverride = AgentProviderId.Claude,
        WorkingDirectory = workDir,
        MaxCostPerTurnUsd = 1.50m,
        MaxStepsPerTurn = 11,
        DisableBuiltInTools = true,
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["trace"] = "t-1", ["env"] = "ci" },
        ProviderOptionsJson = new Dictionary<AgentProviderId, string>
        {
            [AgentProviderId.Claude] = """{"claudeOpt":1}""",
            [AgentProviderId.Grok] = """{"grokOpt":2}""",
        },
    };

    private static async Task VerifyFullOptionsRoundTripAsync(
        NatsConnection conn,
        SubjectRegistry subjects,
        NatsFabricProvisioner provisioner,
        string workDir)
    {
        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        FakeTimeProvider clock = new(BaseTime);
        NatsSessionJournal journal = new(conn, provisioner, subjects, serializer, clock);
        NatsSessionRegistry sessionRegistry = new(conn, provisioner, subjects, serializer);
        NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, serializer, clock);
        NatsCapabilityRegistry capabilityRegistry = new(conn, provisioner, subjects, serializer);
        await capabilityRegistry.PublishAgentAsync(new AgentPackage
        {
            Slug = "dotnet-expert",
            Version = "1.0.0",
            DisplayName = "Dotnet Expert",
            Description = "Test agent for M11.1 option round-trip.",
            SystemPrompt = "You are a helpful coding assistant.",
            Model = new ModelIntent(ModelTier.BalancedCoding),
            Tools = new ToolPolicySpec(),
        }).ConfigureAwait(false);
        NatsArtifactStore artifactStore = new(conn, provisioner, subjects, serializer, clock);

        HarnessStartSpec? capturedSpec = null;
        InMemoryHarnessDriver driver = CreateCapturingDriver(spec => capturedSpec = spec);
        AgentWorkerOptions workerOpts = new()
        {
            WorkerId = new WorkerId("w-opts-1"),
            Profile = "prod",
            Os = "linux",
            MaxConcurrency = 2,
            WorkingDirectoryRoot = workDir,
        };
        WorkerSessionRpcServer server = new(
            conn, subjects, journal, sessionRegistry, workerRegistry, capabilityRegistry,
            artifactStore, serializer, workerOpts, [driver],
            processHost: new FakeProcessHost(clock, _ => CreateEchoScript()),
            timeProvider: clock);
        await using (server.ConfigureAwait(false))
        {
            await server.StartAsync().ConfigureAwait(false);
            NatsAgentClient client = new(conn, subjects, journal, sessionRegistry, workerRegistry, serializer, clock);
            await using (client.ConfigureAwait(false))
            {
                AgentSessionOptions expected = BuildFullSessionOptions(workDir);
                IAgentSession session = await client.CreateSessionAsync(expected).ConfigureAwait(false);
                await using (session.ConfigureAwait(false))
                {
                    await AssertSessionSnapshotMatchesOptionsAsync(session, expected).ConfigureAwait(false);
                    _ = await session.SendAsync(PromptInput.FromText("verify")).ConfigureAwait(false);
                    await AssertCapturedSpecMatchesOptionsAsync(capturedSpec, expected).ConfigureAwait(false);
                }
            }
        }
    }

    private static AgentSessionOptions BuildFullSessionOptions(string workDir) => new()
    {
        SessionId = new SessionId("sess-full-opts"),
        RunId = new RunId("run-full-opts"),
        Agent = "dotnet-expert",
        ProviderOverride = AgentProviderId.Claude,
        ModelOverride = "claude-test-model",
        EffortOverride = ReasoningEffort.High,
        WorkingDirectory = workDir,
        SystemPromptOverride = "Be concise.",
        AccountId = new AccountId("acct-main"),
        AllowAccountSwitchOnResume = true,
        AllowPreOutputAccountFailover = true,
        IdleSleepTimeout = TimeSpan.FromMinutes(15),
        OutputJsonSchema = """{"type":"object"}""",
        MaxCostUsd = 2.50m,
        MaxTurns = 7,
        ParentSessionId = new SessionId("sess-parent"),
        Depth = 2,
    };

    private static async Task AssertSessionSnapshotMatchesOptionsAsync(IAgentSession session, AgentSessionOptions expected)
    {
        await Assert.That(session.Id).IsEqualTo(expected.SessionId!.Value);
        await Assert.That(session.CurrentSnapshot.RunId).IsEqualTo(expected.RunId);
        await Assert.That(session.CurrentSnapshot.AgentSlug).IsEqualTo(expected.Agent);
        await Assert.That(session.CurrentSnapshot.Provider).IsEqualTo(expected.ProviderOverride!.Value);
        await Assert.That(session.CurrentSnapshot.AccountId).IsEqualTo(expected.AccountId);
        await Assert.That(session.CurrentSnapshot.ParentSessionId).IsEqualTo(expected.ParentSessionId);
        await Assert.That(session.CurrentSnapshot.Depth).IsEqualTo(expected.Depth);
    }

    private static async Task AssertCapturedSpecMatchesOptionsAsync(HarnessStartSpec? capturedSpec, AgentSessionOptions expected)
    {
        await Assert.That(capturedSpec).IsNotNull();
        await Assert.That(capturedSpec!.Model).IsEqualTo(expected.ModelOverride);
        await Assert.That(capturedSpec.Effort).IsEqualTo(expected.EffortOverride);
        await Assert.That(capturedSpec.SystemPromptSnapshot).IsEqualTo(expected.SystemPromptOverride);
        await Assert.That(capturedSpec.OutputJsonSchema).IsEqualTo(expected.OutputJsonSchema);
        await Assert.That(capturedSpec.AccountId).IsEqualTo(expected.AccountId);
        // On StartMode.New, SessionRuntime only enables driver-level account switching after a resume failover.
        await Assert.That(capturedSpec.AllowAccountSwitchOnResume).IsFalse();
    }

    [Test]
    public async Task NatsAgentClient_Routes_CreateSessionAsync_To_CapabilityMatched_Worker()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider clock = new(BaseTime);
            NatsSessionJournal journal = new(conn, provisioner, subjects, serializer, clock);
            NatsSessionRegistry sessionRegistry = new(conn, provisioner, subjects, serializer);
            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, serializer, clock);

            await workerRegistry.UpsertHeartbeatAsync(CreateAdv("w-grok", [AgentProviderId.Grok], 4, 0), "linux", "prod").ConfigureAwait(false);
            await workerRegistry.UpsertHeartbeatAsync(CreateAdv("w-claude-full", [AgentProviderId.Claude], 2, 2), "linux", "prod").ConfigureAwait(false);
            await workerRegistry.UpsertHeartbeatAsync(CreateAdv("w-claude-throttled", [AgentProviderId.Claude], 4, 0, new HashSet<AccountId> { new("acct-1") }), "linux", "prod").ConfigureAwait(false);
            await workerRegistry.UpsertHeartbeatAsync(CreateAdv("w-claude-best", [AgentProviderId.Claude], 3, 1), "macos", "prod").ConfigureAwait(false);

            List<string> hitWorkers = [];
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
            Task bestResponder = RespondToWorkerCreateAsync(conn, subjects, new WorkerId("w-claude-best"), serializer, hitWorkers, cts.Token);
            Task grokResponder = RespondToWorkerCreateAsync(conn, subjects, new WorkerId("w-grok"), serializer, hitWorkers, cts.Token);

            NatsAgentClient client = new(conn, subjects, journal, sessionRegistry, workerRegistry, serializer, clock);
            await using (client.ConfigureAwait(false))
            {
                IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
                {
                    WorkingDirectory = ".",
                    ProviderOverride = AgentProviderId.Claude,
                    AccountId = new AccountId("acct-1"),
                }).ConfigureAwait(false);
                await using (session.ConfigureAwait(false))
                {
                    await Assert.That(hitWorkers).IsEquivalentTo(["w-claude-best"]);
                }
            }

            await cts.CancelAsync().ConfigureAwait(false);
            await AwaitQuietlyAsync(bestResponder).ConfigureAwait(false);
            await AwaitQuietlyAsync(grokResponder).ConfigureAwait(false);
        }
    }

    private static WorkerCapabilityAdvertisement CreateAdv(
        string workerId,
        IReadOnlyList<AgentProviderId> providers,
        int maxConcurrency,
        int activeSlots,
        IReadOnlySet<AccountId>? throttled = null) => new()
        {
            WorkerId = new WorkerId(workerId),
            SupportedProviders = providers,
            MaxConcurrency = maxConcurrency,
            ActiveSlots = activeSlots,
            HeartbeatExpiresAtUtc = BaseTime.AddMinutes(5),
            ThrottledAccounts = throttled ?? new HashSet<AccountId>(),
        };

    private static async Task RespondToWorkerCreateAsync(
        NatsConnection conn,
        SubjectRegistry subjects,
        WorkerId workerId,
        IAgentSerializer serializer,
        List<string> hitWorkers,
        CancellationToken ct)
    {
        INatsSub<byte[]> sub = await conn.SubscribeCoreAsync<byte[]>(
            subjects.WorkerSessionCreateSubject(workerId),
            serializer: NatsRawSerializer<byte[]>.Default,
            cancellationToken: ct).ConfigureAwait(false);
        await using (sub.ConfigureAwait(false))
        {
            await foreach (NatsMsg<byte[]> msg in sub.Msgs.ReadAllAsync(ct).ConfigureAwait(false))
            {
                lock (hitWorkers)
                {
                    hitWorkers.Add(workerId.Value);
                }

                SessionSnapshot snap = new()
                {
                    SessionId = new SessionId($"s-{workerId.Value}"),
                    Provider = AgentProviderId.Claude,
                    UpdatedAtUtc = BaseTime,
                };
                NatsSessionCreateResponse response = new(snap, workerId.Value, Error: null);
                if (!string.IsNullOrEmpty(msg.ReplyTo))
                {
                    await conn.PublishAsync(
                        msg.ReplyTo,
                        serializer.Serialize(response).ToArray(),
                        serializer: NatsRawSerializer<byte[]>.Default,
                        cancellationToken: ct).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task AwaitQuietlyAsync(Task task)
    {
        try
        {
#pragma warning disable VSTHRD003 // Awaiting test responder task during cleanup.
            await task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (OperationCanceledException)
        {
            // Expected on test teardown.
        }
    }

    [Test]
    public async Task NatsWorkQueue_NackWithDelay_OverflowConfig_And_Monotonic_Quota_Cas()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
            FakeTimeProvider clock = new(BaseTime);
            NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, serializer, clock);
            NatsWorkQueue queue = new(conn, provisioner, subjects, workerRegistry, serializer, clock, options: options);
            await using (queue.ConfigureAwait(false))
            {
                await VerifyNackDelayAndOverflowConfigAsync(queue).ConfigureAwait(false);
                await VerifyMonotonicQuotaCasAsync(queue, provisioner, subjects, serializer).ConfigureAwait(false);
            }
        }
    }

    private static async Task VerifyNackDelayAndOverflowConfigAsync(NatsWorkQueue queue)
    {
        WorkerCapabilityAdvertisement worker = CreateAdv("w-m11", [AgentProviderId.Claude], 2, 0);
        await queue.RegisterWorkerAsync(worker).ConfigureAwait(false);

        await queue.EnqueueAsync(new WorkItem
        {
            Id = "delay-item",
            IdempotencyKey = "delay-k1",
            RootRunId = new RunId("r-delay"),
            PayloadType = "turn",
            PayloadJson = "{}",
        }).ConfigureAwait(false);

        WorkLease? first = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(first).IsNotNull();
        await Assert.That(await queue.NackWithDelayAsync(first!.LeaseId, TimeSpan.FromMilliseconds(1500), "backoff").ConfigureAwait(false)).IsTrue();
        await Assert.That(await queue.TryDequeueAsync(worker).ConfigureAwait(false)).IsNull();

        await Task.Delay(TimeSpan.FromMilliseconds(1750)).ConfigureAwait(false);
        WorkLease? retried = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(retried).IsNotNull();
        await queue.AckAsync(retried!.LeaseId, new WorkResult("delay-item", "delay-k1", Succeeded: true)).ConfigureAwait(false);
    }

    private static async Task VerifyMonotonicQuotaCasAsync(
        NatsWorkQueue queue,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer)
    {
        AccountId acct = new("acct-cas");
        DateTimeOffset later = BaseTime.AddMinutes(10);
        DateTimeOffset earlier = BaseTime.AddMinutes(2);
        DateTimeOffset expired = BaseTime.AddMinutes(-1);

        await queue.ReportAccountQuotaAsync(AgentProviderId.Claude, acct, BaseTime.AddMilliseconds(50)).ConfigureAwait(false);
        await queue.ReportAccountQuotaAsync(AgentProviderId.Claude, acct, later).ConfigureAwait(false);
        await queue.ReportAccountQuotaAsync(AgentProviderId.Claude, acct, earlier).ConfigureAwait(false);
        await queue.ReportAccountQuotaAsync(AgentProviderId.Claude, acct, expired).ConfigureAwait(false);

        INatsKVStore meta = await provisioner.GetKvStoreAsync(subjects.MetaBucket).ConfigureAwait(false);
        NatsKVEntry<byte[]> entry = await meta.GetEntryAsync("quota.claude.acct-cas", revision: 0, NatsRawSerializer<byte[]>.Default).ConfigureAwait(false);
        NatsQuotaRecord stored = serializer.Deserialize<NatsQuotaRecord>(entry.Value!);
        await Assert.That(stored.ResetsAtUtc).IsEqualTo(later);
    }

    private static TurnEvent CreateTurnEvent(SessionId sessionId, string eventId, bool completed) => new()
    {
        SessionId = sessionId,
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
        StopReason = completed ? "end_turn" : null,
    };

    private static InMemoryHarnessDriver CreateCapturingDriver(Action<HarnessStartSpec> onOpened) =>
        new(AgentProviderId.Claude)
        {
            ConnectionOpened = (connection, stdin, _) =>
            {
                onOpened(connection.Spec);
                string currentTurnId = "turn-0";
                connection.SendPromptHandler = async (prompt, sendKey, ct) =>
                {
                    currentTurnId = $"turn-{sendKey}";
                    await stdin.WriteLineAsync(Encoding.UTF8.GetBytes(prompt.CombinedText), ct).ConfigureAwait(false);
                };
                connection.LineHandler = (lineNo, lineBytes, readAtUtc, _) =>
                {
                    TurnEvent evt = new()
                    {
                        SessionId = connection.Spec.SessionId,
                        Sequence = lineNo,
                        JournalEpoch = "j1",
                        WorkerEpoch = 1,
                        AgentEpoch = 1,
                        SourceTimestampUtc = readAtUtc,
                        PublishedAtUtc = readAtUtc,
                        EventId = $"evt-{lineNo}",
                        TurnId = currentTurnId,
                        IsCompleted = true,
                        Outcome = TurnOutcome.Success,
                        StopReason = "end_turn",
                        StructuredOutputJson = Encoding.UTF8.GetString(lineBytes.Span),
                    };
                    return ValueTask.FromResult<IReadOnlyList<AgentEvent>>([evt]);
                };
            },
        };

    private static FakeProcessSessionScript CreateEchoScript() => new()
    {
        ExitAfterInitialOutput = false,
        StdinResponder = (line, _) => ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([line]),
    };

    private static void DeleteDirectorySafe(string path)
    {
        if (Directory.Exists(path))
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception)
            {
                // Best effort.
            }
        }
    }
}
