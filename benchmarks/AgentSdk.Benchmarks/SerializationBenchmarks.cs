using System.Buffers;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Nats.Serialization;
using AgentSdk.Serialization.Protobuf;
using AgentSdk.Serialization.Protobuf.Effects;
using BenchmarkDotNet.Attributes;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class SerializationBenchmarks
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    private ProtobufAgentSerializer _protobuf = null!;
    private SystemTextJsonAgentSerializer _stj = null!;
    private IAgentSerializer _lenient = null!;

    private ContentDeltaEvent _delta = null!;
    private TurnEvent _turn = null!;
    private SessionSnapshot _snapshot = null!;
    private EffectWireEnvelope _effect = null!;

    private byte[] _deltaProto = [];
    private byte[] _deltaJson = [];
    private byte[] _turnProto = [];
    private byte[] _turnJson = [];
    private byte[] _snapshotProto = [];
    private byte[] _snapshotJson = [];
    private byte[] _snapshotLenientJson = [];
    private byte[] _effectProto = [];

    private ArrayBufferWriter<byte> _writer = null!;

    [GlobalSetup]
    public void Setup()
    {
        _protobuf = ProtobufAgentSerializer.Default;
        _stj = new SystemTextJsonAgentSerializer();
        _lenient = NatsSerializerFactory.CreateDefault();
        _writer = new ArrayBufferWriter<byte>(1024);

        SessionId sessionId = new("sess-bench-ser");
        _delta = CreateDeltaEvent(sessionId);
        _turn = CreateTurnEvent(sessionId);
        _snapshot = CreateSnapshot(sessionId);
        _effect = CreateEffectEnvelope();

        _deltaProto = _protobuf.Serialize<AgentEvent>(_delta).ToArray();
        _deltaJson = _stj.Serialize<AgentEvent>(_delta).ToArray();
        _turnProto = _protobuf.Serialize<AgentEvent>(_turn).ToArray();
        _turnJson = _stj.Serialize<AgentEvent>(_turn).ToArray();
        _snapshotProto = _protobuf.Serialize(_snapshot).ToArray();
        _snapshotJson = _stj.Serialize(_snapshot).ToArray();
        _snapshotLenientJson = _lenient.Serialize(_snapshot).ToArray();
        _effectProto = _protobuf.Serialize(_effect).ToArray();
    }

    [Benchmark(Baseline = true)]
    public int ProtobufSerializeContentDeltaBufferWriter()
    {
        _writer.Clear();
        _protobuf.Serialize<AgentEvent>(_delta, _writer);
        return _writer.WrittenCount;
    }

    [Benchmark]
    public ReadOnlyMemory<byte> ProtobufSerializeContentDelta() => _protobuf.Serialize<AgentEvent>(_delta);

    [Benchmark]
    public ReadOnlyMemory<byte> StjSerializeContentDelta() => _stj.Serialize<AgentEvent>(_delta);

    [Benchmark]
    public int StjSerializeContentDeltaBufferWriter()
    {
        _writer.Clear();
        _stj.Serialize<AgentEvent>(_delta, _writer);
        return _writer.WrittenCount;
    }

    [Benchmark]
    public ReadOnlyMemory<byte> LenientSerializeContentDelta() => _lenient.Serialize<AgentEvent>(_delta);

    [Benchmark]
    public int NatsFactorySerializeContentDeltaBufferWriter()
    {
        _writer.Clear();
        _lenient.Serialize<AgentEvent>(_delta, _writer);
        return _writer.WrittenCount;
    }

    [Benchmark]
    public AgentEvent ProtobufDeserializeContentDelta() => _protobuf.Deserialize<AgentEvent>(_deltaProto);

    [Benchmark]
    public AgentEvent StjDeserializeContentDelta() => _stj.Deserialize<AgentEvent>(_deltaJson);

    [Benchmark]
    public AgentEvent LenientDeserializeContentDelta() => _lenient.Deserialize<AgentEvent>(_deltaJson);

    [Benchmark]
    public ReadOnlyMemory<byte> ProtobufSerializeTurnEvent() => _protobuf.Serialize<AgentEvent>(_turn);

    [Benchmark]
    public ReadOnlyMemory<byte> StjSerializeTurnEvent() => _stj.Serialize<AgentEvent>(_turn);

    [Benchmark]
    public int StjSerializeTurnEventBufferWriter()
    {
        _writer.Clear();
        _stj.Serialize<AgentEvent>(_turn, _writer);
        return _writer.WrittenCount;
    }

    [Benchmark]
    public int NatsFactorySerializeTurnEventBufferWriter()
    {
        _writer.Clear();
        _lenient.Serialize<AgentEvent>(_turn, _writer);
        return _writer.WrittenCount;
    }

    [Benchmark]
    public AgentEvent ProtobufDeserializeTurnEvent() => _protobuf.Deserialize<AgentEvent>(_turnProto);

    [Benchmark]
    public AgentEvent LenientDeserializeTurnEvent() => _lenient.Deserialize<AgentEvent>(_turnJson);

    [Benchmark]
    public ReadOnlyMemory<byte> ProtobufSerializeSnapshot() => _protobuf.Serialize(_snapshot);

    [Benchmark]
    public ReadOnlyMemory<byte> StjSerializeSnapshot() => _stj.Serialize(_snapshot);

    [Benchmark]
    public int StjSerializeSnapshotBufferWriter()
    {
        _writer.Clear();
        _stj.Serialize(_snapshot, _writer);
        return _writer.WrittenCount;
    }

    [Benchmark]
    public int NatsFactorySerializeSnapshotBufferWriter()
    {
        _writer.Clear();
        _lenient.Serialize(_snapshot, _writer);
        return _writer.WrittenCount;
    }

    [Benchmark]
    public SessionSnapshot ProtobufDeserializeSnapshot() => _protobuf.Deserialize<SessionSnapshot>(_snapshotProto);

    [Benchmark]
    public SessionSnapshot StjDeserializeSnapshot() => _lenient.Deserialize<SessionSnapshot>(_snapshotLenientJson);

    [Benchmark]
    public ReadOnlyMemory<byte> ProtobufSerializeEffectEnvelope() => _protobuf.Serialize(_effect);

    [Benchmark]
    public EffectWireEnvelope ProtobufDeserializeEffectEnvelope() => _protobuf.Deserialize<EffectWireEnvelope>(_effectProto);

    private static ContentDeltaEvent CreateDeltaEvent(SessionId sessionId) => new()
    {
        SessionId = sessionId,
        Sequence = 42,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 3,
        SourceLine = 128,
        SourceTimestampUtc = BaseTime,
        PublishedAtUtc = BaseTime,
        EventId = "evt-delta-42",
        ItemId = "item-1",
        ByteOffset = 2048,
        DeltaText = "streaming token chunk for benchmarking protobuf vs stj",
    };

    private static TurnEvent CreateTurnEvent(SessionId sessionId) => new()
    {
        SessionId = sessionId,
        Sequence = 43,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 3,
        SourceLine = 129,
        SourceTimestampUtc = BaseTime,
        PublishedAtUtc = BaseTime,
        EventId = "evt-turn-43",
        TurnId = "turn-43",
        IsCompleted = true,
        PromptKey = "send-key-1",
        Outcome = TurnOutcome.Success,
        StopReason = "end_turn",
        DurationMs = 1234,
    };

    private static SessionSnapshot CreateSnapshot(SessionId sessionId) => new()
    {
        SessionId = sessionId,
        Provider = AgentProviderId.Claude,
        RunId = new RunId("run-bench"),
        AgentSlug = "implementer",
        AccountId = new AccountId("acct-1"),
        State = SessionState.WarmIdle,
        LastSequence = 43,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 3,
        CompletedTurns = 5,
        TotalInputTokens = 12_000,
        TotalOutputTokens = 3_500,
        TotalCacheReadTokens = 40_000,
        TotalSpentUsd = 0.42m,
        LastCacheReadRatio = 0.77,
        AdmittedSendKeys = new HashSet<string>(StringComparer.Ordinal) { "send-key-1", "send-key-2" },
        ActiveProcess = new ProcessIdentity(9001, BaseTime.UtcTicks, 9000),
        UpdatedAtUtc = BaseTime,
    };

    private static EffectWireEnvelope CreateEffectEnvelope() => new()
    {
        EffectId = "eff-bench-1",
        IdempotencyKey = "idem-bench-1",
        RootRunId = new RunId("run-bench"),
        PriorityLane = 1,
        RoutingMode = 1,
        PreferredWorkerId = new WorkerId("w-1"),
        PreferredAccountId = new AccountId("acct-1"),
        RequiredProvider = AgentProviderId.Claude,
        FallbackProviders = [AgentProviderId.Grok],
        PlacementTags = ["linux", "ssd"],
        RequiredHostCapabilities = ["sandbox"],
        MaxDeliver = 5,
        AckWaitMs = 30_000,
        CacheWarmUntilUtc = BaseTime.AddMinutes(5),
        Kind = EffectWireKind.SpawnAgent,
        SpawnAgent = new SpawnAgentWireEffect("dotnet-expert", "implement", "Fix issue"),
    };
}
