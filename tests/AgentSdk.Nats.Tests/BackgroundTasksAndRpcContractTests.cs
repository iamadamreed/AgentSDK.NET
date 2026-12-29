using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Nats.Client;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Worker;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class BackgroundTasksAndRpcContractTests
{
    [Test]
    public async Task NatsJsonContext_Has_No_Converters_And_RoundTrips_BackgroundTask_And_Origin_Types()
    {
        await Assert.That(NatsJsonContext.Default.Options.Converters.Count).IsEqualTo(0);

        BackgroundTaskInfo task = new()
        {
            TaskId = "bg-1",
            Status = BackgroundTaskStatus.Running,
            Kind = "bash",
            Description = "Long compile",
            ToolUseId = "tool-42",
            StartedAtUtc = DateTimeOffset.UtcNow,
        };

        string taskJson = JsonSerializer.Serialize(task, NatsJsonContext.Default.BackgroundTaskInfo);
        BackgroundTaskInfo taskRt = JsonSerializer.Deserialize(taskJson, NatsJsonContext.Default.BackgroundTaskInfo)!;
        await Assert.That(taskRt).IsEqualTo(task);

        IReadOnlyList<BackgroundTaskInfo> list = [task];
        string listJson = JsonSerializer.Serialize(list, NatsJsonContext.Default.IReadOnlyListBackgroundTaskInfo);
        IReadOnlyList<BackgroundTaskInfo> listRt = JsonSerializer.Deserialize(listJson, NatsJsonContext.Default.IReadOnlyListBackgroundTaskInfo)!;
        await Assert.That(listRt.Count).IsEqualTo(1);
        await Assert.That(listRt[0].TaskId).IsEqualTo("bg-1");

        IReadOnlyDictionary<string, BackgroundTaskInfo> dict = new Dictionary<string, BackgroundTaskInfo>(StringComparer.Ordinal)
        {
            [task.TaskId] = task,
        };
        string dictJson = JsonSerializer.Serialize(dict, NatsJsonContext.Default.IReadOnlyDictionaryStringBackgroundTaskInfo);
        IReadOnlyDictionary<string, BackgroundTaskInfo> dictRt =
            JsonSerializer.Deserialize(dictJson, NatsJsonContext.Default.IReadOnlyDictionaryStringBackgroundTaskInfo)!;
        await Assert.That(dictRt["bg-1"].Status).IsEqualTo(BackgroundTaskStatus.Running);

        string originJson = JsonSerializer.Serialize(TurnOrigin.Autonomous, NatsJsonContext.Default.TurnOrigin);
        TurnOrigin originRt = JsonSerializer.Deserialize(originJson, NatsJsonContext.Default.TurnOrigin);
        await Assert.That(originRt).IsEqualTo(TurnOrigin.Autonomous);

        string statusJson = JsonSerializer.Serialize(BackgroundTaskStatus.Stopped, NatsJsonContext.Default.BackgroundTaskStatus);
        BackgroundTaskStatus statusRt = JsonSerializer.Deserialize(statusJson, NatsJsonContext.Default.BackgroundTaskStatus);
        await Assert.That(statusRt).IsEqualTo(BackgroundTaskStatus.Stopped);
    }

    [Test]
    public async Task NatsLenientAgentEventSerializer_Recognizes_BackgroundTasks_Unescaped_And_Escaped()
    {
        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        BackgroundTasksChangedEvent evt = new()
        {
            SessionId = new SessionId("sess-bg-json"),
            Sequence = 5,
            JournalEpoch = "j1",
            WorkerEpoch = 1,
            AgentEpoch = 1,
            SourceLine = 10,
            SourceTimestampUtc = DateTimeOffset.UtcNow,
            PublishedAtUtc = DateTimeOffset.UtcNow,
            EventId = "evt-bg-json",
            ActiveTasks =
            [
                new BackgroundTaskInfo
                {
                    TaskId = "task-a",
                    Status = BackgroundTaskStatus.Running,
                    Description = "watch files",
                },
            ],
        };

        ReadOnlyMemory<byte> unescapedBytes = serializer.Serialize<AgentEvent>(evt);
        AgentEvent decodedUnescaped = serializer.Deserialize<AgentEvent>(unescapedBytes.Span);
        await Assert.That(decodedUnescaped).IsTypeOf<BackgroundTasksChangedEvent>();
        await Assert.That(((BackgroundTasksChangedEvent)decodedUnescaped).ActiveTasks.Count).IsEqualTo(1);

        // Escape the 'b' in "background_tasks" to exercise the reader.ValueIsEscaped fallback path.
        string rawJson = Encoding.UTF8.GetString(unescapedBytes.Span);
        string escapedJson = rawJson.Replace("\"background_tasks\"", "\"\\u0062ackground_tasks\"", StringComparison.Ordinal);
        AgentEvent decodedEscaped = serializer.Deserialize<AgentEvent>(Encoding.UTF8.GetBytes(escapedJson));
        await Assert.That(decodedEscaped).IsTypeOf<BackgroundTasksChangedEvent>();
        await Assert.That(((BackgroundTasksChangedEvent)decodedEscaped).ActiveTasks[0].TaskId).IsEqualTo("task-a");
    }

    [Test]
    public async Task NatsSessionCreateRequest_RoundTrips_BackgroundTask_Timeouts()
    {
        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        NatsSessionCreateRequest original = new()
        {
            SessionId = "sess-timeouts",
            DisableBackgroundTasks = false,
            BackgroundTaskHoldTimeout = TimeSpan.FromMinutes(15),
            AutonomousTurnGraceWindow = TimeSpan.FromSeconds(45),
        };

        ReadOnlyMemory<byte> bytes = serializer.Serialize(original);
        NatsSessionCreateRequest decoded = serializer.Deserialize<NatsSessionCreateRequest>(bytes.Span);

        await Assert.That(decoded.DisableBackgroundTasks).IsFalse();
        await Assert.That(decoded.BackgroundTaskHoldTimeout).IsEqualTo(TimeSpan.FromMinutes(15));
        await Assert.That(decoded.AutonomousTurnGraceWindow).IsEqualTo(TimeSpan.FromSeconds(45));
    }

    [Test]
    public async Task MapRpcError_And_WorkerMapException_RoundTrip_StartupFailed_And_Typed_Errors()
    {
        SessionId sid = new("sess-err");
        Exception startup = NatsAgentClient.MapRpcError(new NatsRpcError("STARTUP_FAILED", "bad cli"), sid);
        await Assert.That(startup).IsTypeOf<AgentStartupException>();
        await Assert.That(startup.Message).IsEqualTo("bad cli");

        await Assert.That(WorkerSessionRpcServer.MapException(new AgentStartupException("boom")).Code)
            .IsEqualTo("STARTUP_FAILED");
        await Assert.That(WorkerSessionRpcServer.MapException(new SessionNotFoundException(sid)).Code)
            .IsEqualTo("SESSION_NOT_FOUND");
        await Assert.That(WorkerSessionRpcServer.MapException(new SessionConflictException(sid, "conflict")).Code)
            .IsEqualTo("SESSION_CONFLICT");
        await Assert.That(WorkerSessionRpcServer.MapException(new CapabilityNotSupportedException(AgentProviderId.Claude, "bg")).Code)
            .IsEqualTo("CAPABILITY_NOT_SUPPORTED");
        await Assert.That(WorkerSessionRpcServer.MapException(new PermissionDeniedException("denied")).Code)
            .IsEqualTo("PERMISSION_DENIED");
        await Assert.That(WorkerSessionRpcServer.MapException(new GovernanceViolationException("gov")).Code)
            .IsEqualTo("GOVERNANCE_VIOLATION");
        await Assert.That(WorkerSessionRpcServer.MapException(new QuotaExceededException(AgentProviderId.Claude, new AccountId("a"), "5h", null, "quota")).Code)
            .IsEqualTo("QUOTA_EXCEEDED");
    }

    [Test]
    public async Task WorkerSessionRpcServer_Forwards_Volatile_Deltas_And_Tracks_Background_Slots_And_Reentry()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();

        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            WorkerSessionRpcServer server = CreateTestRpcServer(conn, provisioner, subjects, serializer, maxConcurrency: 1);
            await using (server.ConfigureAwait(false))
            {
                await VerifyVolatileForwardingAndSlotsAsync(conn, subjects, serializer, server).ConfigureAwait(false);
            }
        }
    }

    private static WorkerSessionRpcServer CreateTestRpcServer(
        NatsConnection conn,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        int maxConcurrency)
    {
        NatsSessionJournal journal = new(conn, provisioner, subjects, serializer);
        NatsSessionRegistry sessionRegistry = new(conn, provisioner, subjects, serializer);
        NatsWorkerRegistry workerRegistry = new(conn, provisioner, subjects, serializer);
        NatsCapabilityRegistry capabilityRegistry = new(conn, provisioner, subjects, serializer);
        NatsArtifactStore artifactStore = new(conn, provisioner, subjects, serializer);

        AgentWorkerOptions options = new()
        {
            WorkerId = new WorkerId("w-bg-test"),
            MaxConcurrency = maxConcurrency,
        };

        return new WorkerSessionRpcServer(
            conn,
            subjects,
            journal,
            sessionRegistry,
            workerRegistry,
            capabilityRegistry,
            artifactStore,
            serializer,
            options,
            drivers: []);
    }

    private static async Task VerifyVolatileForwardingAndSlotsAsync(
        NatsConnection conn,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        WorkerSessionRpcServer server)
    {
        SessionId sessionA = new("sess-a");
        SessionId sessionB = new("sess-b");
        StubSession stubA = new(sessionA, new SessionSnapshot
        {
            SessionId = sessionA,
            Provider = AgentProviderId.Claude,
            State = SessionState.WarmIdle,
            ActiveBackgroundTasks = new Dictionary<string, BackgroundTaskInfo>(StringComparer.Ordinal)
            {
                ["bg-1"] = new() { TaskId = "bg-1", Status = BackgroundTaskStatus.Running },
            },
        });

        server.TrackOwnedSessionForTesting(stubA, initialClientId: "client-live-1");

        // ActiveTurnCount includes the session with active background tasks (drain waits on it).
        await Assert.That(server.ActiveTurnCount).IsEqualTo(1);

        // MaxConcurrency == 1: another session cannot acquire a slot, but sessionA can re-enter.
        await Assert.That(server.TryAcquireTurnSlot(sessionB.Value)).IsFalse();
        await Assert.That(server.TryAcquireTurnSlot(sessionA.Value)).IsTrue();

        // Autonomous volatile delta forwarding reaches ClientLiveSubject.
        string liveSubject = subjects.ClientLiveSubject("client-live-1");
        INatsSub<byte[]> sub = await conn
            .SubscribeCoreAsync(liveSubject, serializer: NatsRawSerializer<byte[]>.Default)
            .ConfigureAwait(false);
        await using (sub.ConfigureAwait(false))
        {
            await conn.PingAsync().ConfigureAwait(false);

            ContentDeltaEvent delta = new()
            {
                SessionId = sessionA,
                Sequence = 99,
                JournalEpoch = "j1",
                WorkerEpoch = 1,
                AgentEpoch = 1,
                SourceLine = 1,
                SourceTimestampUtc = DateTimeOffset.UtcNow,
                PublishedAtUtc = DateTimeOffset.UtcNow,
                EventId = "evt-delta-auto",
                ItemId = "item-1",
                ByteOffset = 0,
                DeltaText = "autonomous chunk",
                Kind = ContentDeltaKind.Text,
            };

            server.EnqueueVolatileEvent(sessionA, delta);

            using CancellationTokenSource waitCts = new(TimeSpan.FromSeconds(5));
            NatsMsg<byte[]> received = await sub.Msgs.ReadAsync(waitCts.Token).ConfigureAwait(false);
            AgentEvent decoded = serializer.Deserialize<AgentEvent>(received.Data!);
            await Assert.That(decoded).IsTypeOf<ContentDeltaEvent>();
            await Assert.That(((ContentDeltaEvent)decoded).DeltaText).IsEqualTo("autonomous chunk");
        }
    }

    private sealed class StubSession(SessionId id, SessionSnapshot snapshot) : IAgentSession
    {
        public SessionId Id { get; } = id;

        public AgentProviderId Provider => snapshot.Provider;

        public AgentCapabilities Capabilities { get; } = new(
            SupportsResume: false,
            SupportsFork: false,
            SupportsStructuredOutput: false,
            SupportsImages: false,
            SupportsAudio: false,
            SupportsReasoningEffort: false,
            SupportsHttpMcp: false,
            SupportsStdioMcp: false,
            SupportsWarmMultiTurn: false);

        public SessionSnapshot CurrentSnapshot => snapshot;

        public Task<TurnResult> SendAsync(PromptInput prompt, SendOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<AgentEvent> StreamTurnAsync(PromptInput prompt, SendOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<AgentEvent> WatchEventsAsync(ulong afterSequence = 0, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task InterruptAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task ResolveInteractionAsync(InteractionResolution resolution, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IAgentSession> ForkAsync(SessionForkOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task WarmAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task SleepAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task CloseAsync(SessionCloseReason reason = SessionCloseReason.Completed, CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
