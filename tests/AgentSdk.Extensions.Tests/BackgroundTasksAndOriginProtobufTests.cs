using System.Buffers;
using System.Collections.Frozen;
using System.Diagnostics.Metrics;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Serialization.Protobuf;
using Google.Protobuf;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Extensions.Tests;

public sealed class BackgroundTasksAndOriginProtobufTests
{
    private static readonly ProtobufAgentSerializer Serializer = ProtobufAgentSerializer.Default;
    private static readonly SessionId TestSessionId = new("sess-proto-bg-01");
    private static readonly DateTimeOffset StartedAt = new DateTimeOffset(2026, 12, 28, 10, 0, 0, 123, TimeSpan.FromHours(-5)).AddTicks(4567);
    private static readonly DateTimeOffset CompletedAt = new DateTimeOffset(2026, 12, 28, 10, 5, 30, 987, TimeSpan.FromMinutes(330)).AddTicks(1234);

    [Test]
    public async Task BackgroundTasksChangedEvent_RoundTrips_Base_Concrete_And_BufferWriter()
    {
        BackgroundTasksChangedEvent original = CreateBackgroundTasksEvent();

        ReadOnlyMemory<byte> baseBytes = Serializer.Serialize<AgentEvent>(original);
        ReadOnlyMemory<byte> concreteBytes = Serializer.Serialize(original);
        ArrayBufferWriter<byte> writer = new();
        Serializer.Serialize<AgentEvent>(original, writer);

        await Assert.That(concreteBytes.ToArray()).IsEquivalentTo(baseBytes.ToArray());
        await Assert.That(writer.WrittenMemory.ToArray()).IsEquivalentTo(baseBytes.ToArray());

        AgentEvent decodedBase = Serializer.Deserialize<AgentEvent>(baseBytes.Span);
        BackgroundTasksChangedEvent decodedConcrete = Serializer.Deserialize<BackgroundTasksChangedEvent>(concreteBytes.Span);

        await Assert.That(decodedBase).IsTypeOf<BackgroundTasksChangedEvent>();
        await AssertBackgroundTasksEqualAsync((BackgroundTasksChangedEvent)decodedBase, original).ConfigureAwait(false);
        await AssertBackgroundTasksEqualAsync(decodedConcrete, original).ConfigureAwait(false);
    }

    [Test]
    public async Task TurnEvent_Origin_RoundTrips_Via_Span_Decoder_For_User_And_Autonomous()
    {
        TurnEvent autonomous = CreateTurnEvent(TurnOrigin.Autonomous);
        TurnEvent user = CreateTurnEvent(TurnOrigin.User);

        byte[] autoBytes = Serializer.Serialize<AgentEvent>(autonomous).ToArray();
        byte[] userBytes = Serializer.Serialize<AgentEvent>(user).ToArray();

        TurnEvent decodedAuto = (TurnEvent)Serializer.Deserialize<AgentEvent>(autoBytes);
        TurnEvent decodedUser = (TurnEvent)Serializer.Deserialize<AgentEvent>(userBytes);

        await Assert.That(decodedAuto.Origin).IsEqualTo(TurnOrigin.Autonomous);
        await Assert.That(decodedAuto.Model).IsEqualTo("claude-sonnet-4-6");
        await Assert.That(decodedAuto.TurnId).IsEqualTo("turn-bg-1");
        await Assert.That(decodedUser.Origin).IsEqualTo(TurnOrigin.User);

        // Proto3 default enum value (0) should be omitted from wire bytes (2-byte tag + 1-byte varint = 3 bytes).
        await Assert.That(autoBytes.Length).IsEqualTo(userBytes.Length + 3);
    }

    [Test]
    public async Task TurnResult_Origin_RoundTrips_Losslessly()
    {
        TurnResult original = new()
        {
            SessionId = TestSessionId,
            TurnId = "turn-bg-2",
            SendKey = "send-2",
            Outcome = TurnOutcome.Success,
            ResponseText = "Background task finished.",
            DurationMs = 1234,
            Origin = TurnOrigin.Autonomous,
            Model = "claude-opus-4-6",
            Errors = ["warn-1"],
        };

        ReadOnlyMemory<byte> bytes = Serializer.Serialize(original);
        TurnResult decoded = Serializer.Deserialize<TurnResult>(bytes.Span);

        await Assert.That(decoded.Origin).IsEqualTo(TurnOrigin.Autonomous);
        await Assert.That(decoded.TurnId).IsEqualTo("turn-bg-2");
        await Assert.That(decoded.ResponseText).IsEqualTo("Background task finished.");
        await Assert.That(decoded.Model).IsEqualTo("claude-opus-4-6");
        await Assert.That(decoded.Errors).IsEquivalentTo(["warn-1"]);
    }

    [Test]
    public async Task SessionSnapshot_Fields_31_To_36_RoundTrip_Losslessly()
    {
        BackgroundTaskInfo task = new()
        {
            TaskId = "bg-task-1",
            Status = BackgroundTaskStatus.Running,
            Kind = "bash",
            Description = "Run integration tests",
            ToolUseId = "tool-99",
            StartedAtUtc = StartedAt,
            CompletedAtUtc = null,
            Summary = "Running...",
        };

        SessionSnapshot original = new()
        {
            SessionId = TestSessionId,
            Provider = AgentProviderId.Claude,
            State = SessionState.WarmIdle,
            LastSequence = 42,
            CompletedTurns = 3,
            CompletedAutonomousTurns = 2,
            TotalInputTokens = 1000,
            TotalOutputTokens = 500,
            TotalCacheReadTokens = 250,
            TotalCacheWriteTokens = 300,
            TotalCacheWrite5mTokens = 120,
            TotalCacheWrite1hTokens = 180,
            TotalSpentUsd = 1.23456m,
            LastCumulativeProcessCostUsd = 0.98765m,
            UnknownEventCount = 4,
            ActiveBackgroundTasks = new Dictionary<string, BackgroundTaskInfo>(StringComparer.Ordinal)
            {
                [task.TaskId] = task,
            },
            UpdatedAtUtc = CompletedAt,
        };

        ReadOnlyMemory<byte> bytes = Serializer.Serialize(original);
        SessionSnapshot decoded = Serializer.Deserialize<SessionSnapshot>(bytes.Span);

        await Assert.That(decoded.CompletedAutonomousTurns).IsEqualTo(2);
        await Assert.That(decoded.TotalCacheWrite5mTokens).IsEqualTo(120UL);
        await Assert.That(decoded.TotalCacheWrite1hTokens).IsEqualTo(180UL);
        await Assert.That(decoded.LastCumulativeProcessCostUsd).IsEqualTo(0.98765m);
        await Assert.That(decoded.UnknownEventCount).IsEqualTo(4);
        await Assert.That(decoded.ActiveBackgroundTasks.Count).IsEqualTo(1);
        await AssertTaskInfoEqualAsync(decoded.ActiveBackgroundTasks["bg-task-1"], task).ConfigureAwait(false);

        SessionSnapshot empty = original with
        {
            LastCumulativeProcessCostUsd = null,
            ActiveBackgroundTasks = FrozenDictionary<string, BackgroundTaskInfo>.Empty,
        };
        SessionSnapshot decodedEmpty = Serializer.Deserialize<SessionSnapshot>(Serializer.Serialize(empty).Span);
        await Assert.That(decodedEmpty.LastCumulativeProcessCostUsd).IsNull();
        await Assert.That(decodedEmpty.ActiveBackgroundTasks.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Unknown_TurnOrigin_And_BackgroundTaskStatus_Enums_Decode_Leniently_And_Record_Metric()
    {
        List<string> discriminators = [];
        using MeterListener listener = CreateUnknownEventListener(discriminators);

        byte[] turnBytes = BuildRawTurnEnvelopeWithOrigin(originValue: 99);
        TurnEvent decodedTurn = (TurnEvent)Serializer.Deserialize<AgentEvent>(turnBytes);
        await Assert.That(decodedTurn.Origin).IsEqualTo(TurnOrigin.User);
        await Assert.That(discriminators).Contains("enum:TurnOriginProto:99");

        byte[] bgBytes = BuildRawBackgroundTasksEnvelopeWithStatus(statusValue: 99);
        BackgroundTasksChangedEvent decodedBg = (BackgroundTasksChangedEvent)Serializer.Deserialize<AgentEvent>(bgBytes);
        await Assert.That(decodedBg.ActiveTasks.Count).IsEqualTo(1);
        await Assert.That(decodedBg.ActiveTasks[0].Status).IsEqualTo(BackgroundTaskStatus.Unspecified);
        await Assert.That(discriminators).Contains("enum:BackgroundTaskStatusProto:99");
    }

    [Test]
    public async Task Unknown_Envelope_Field_24_Still_Decodes_As_UnknownAgentEvent()
    {
        List<string> discriminators = [];
        using MeterListener listener = CreateUnknownEventListener(discriminators);

        byte[] unknownFieldBytes = BuildEnvelopeWithPayloadField(fieldNumber: 24, payload: [0x0A, 0x02, (byte)'h', (byte)'i']);
        AgentEvent decoded = Serializer.Deserialize<AgentEvent>(unknownFieldBytes);

        await Assert.That(decoded).IsTypeOf<UnknownAgentEvent>();
        UnknownAgentEvent unknown = (UnknownAgentEvent)decoded;
        await Assert.That(unknown.RawDiscriminator).IsEqualTo("protobuf:field_24");
        await Assert.That(discriminators).Contains("protobuf:field_24");
    }

    private static MeterListener CreateUnknownEventListener(List<string> discriminators)
    {
        string meterName = AgentSdkDiagnostics.Meter.Name;
        string unknownEventsName = AgentSdkDiagnostics.UnknownEvents.Name;
        MeterListener listener = new();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (string.Equals(instrument.Meter.Name, meterName, StringComparison.Ordinal)
                && string.Equals(instrument.Name, unknownEventsName, StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (string.Equals(tag.Key, "wire.discriminator", StringComparison.Ordinal) && tag.Value is string disc)
                {
                    lock (discriminators)
                    {
                        discriminators.Add(disc);
                    }
                }
            }
        });
        listener.Start();
        return listener;
    }

    private static byte[] BuildRawTurnEnvelopeWithOrigin(int originValue)
    {
        using MemoryStream payloadStream = new();
        using (CodedOutputStream payload = new(payloadStream, leaveOpen: true))
        {
            payload.WriteTag(1, WireFormat.WireType.LengthDelimited);
            payload.WriteString("t-unknown-origin");
            payload.WriteTag(22, WireFormat.WireType.Varint);
            payload.WriteInt32(originValue);
            payload.Flush();
        }

        return BuildEnvelopeWithPayloadField(11, payloadStream.ToArray());
    }

    private static byte[] BuildRawBackgroundTasksEnvelopeWithStatus(int statusValue)
    {
        using MemoryStream taskStream = new();
        using (CodedOutputStream task = new(taskStream, leaveOpen: true))
        {
            task.WriteTag(1, WireFormat.WireType.LengthDelimited);
            task.WriteString("bg-unknown");
            task.WriteTag(2, WireFormat.WireType.Varint);
            task.WriteInt32(statusValue);
            task.Flush();
        }

        using MemoryStream payloadStream = new();
        using (CodedOutputStream payload = new(payloadStream, leaveOpen: true))
        {
            payload.WriteTag(1, WireFormat.WireType.LengthDelimited);
            payload.WriteBytes(ByteString.CopyFrom(taskStream.ToArray()));
            payload.Flush();
        }

        return BuildEnvelopeWithPayloadField(23, payloadStream.ToArray());
    }

    private static byte[] BuildEnvelopeWithPayloadField(int fieldNumber, byte[] payload)
    {
        using MemoryStream envStream = new();
        using (CodedOutputStream env = new(envStream, leaveOpen: true))
        {
            env.WriteTag(1, WireFormat.WireType.LengthDelimited);
            env.WriteString(TestSessionId.Value);
            env.WriteTag(2, WireFormat.WireType.Varint);
            env.WriteUInt64(7);
            env.WriteTag(3, WireFormat.WireType.LengthDelimited);
            env.WriteString("j1");
            env.WriteTag(9, WireFormat.WireType.LengthDelimited);
            env.WriteString("evt-raw");
            env.WriteTag(fieldNumber, WireFormat.WireType.LengthDelimited);
            env.WriteBytes(ByteString.CopyFrom(payload));
            env.Flush();
        }

        return envStream.ToArray();
    }

    private static BackgroundTasksChangedEvent CreateBackgroundTasksEvent() => new()
    {
        SessionId = TestSessionId,
        Sequence = 10,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 3,
        SourceLine = 44,
        SourceTimestampUtc = StartedAt,
        PublishedAtUtc = CompletedAt,
        EventId = "evt-bg-1",
        ActiveTasks =
        [
            new BackgroundTaskInfo
            {
                TaskId = "t1",
                Status = BackgroundTaskStatus.Running,
                Kind = "shell",
                Description = "Build solution",
                ToolUseId = "tool-1",
                StartedAtUtc = StartedAt,
            },
            new BackgroundTaskInfo
            {
                TaskId = "t2",
                Status = BackgroundTaskStatus.Completed,
                Kind = "subagent",
                Description = "Audit code",
                ToolUseId = "tool-2",
                StartedAtUtc = StartedAt,
                CompletedAtUtc = CompletedAt,
                Summary = "Passed",
            },
        ],
    };

    private static TurnEvent CreateTurnEvent(TurnOrigin origin) => new()
    {
        SessionId = TestSessionId,
        Sequence = 11,
        JournalEpoch = "j1",
        WorkerEpoch = 2,
        AgentEpoch = 3,
        SourceLine = 45,
        SourceTimestampUtc = StartedAt,
        PublishedAtUtc = CompletedAt,
        EventId = "evt-turn-bg",
        TurnId = "turn-bg-1",
        IsCompleted = true,
        PromptKey = "pk-1",
        Outcome = TurnOutcome.Success,
        DurationMs = 500,
        Model = "claude-sonnet-4-6",
        Origin = origin,
    };

    private static async Task AssertBackgroundTasksEqualAsync(
        BackgroundTasksChangedEvent actual,
        BackgroundTasksChangedEvent expected)
    {
        await Assert.That(actual.SessionId).IsEqualTo(expected.SessionId);
        await Assert.That(actual.Sequence).IsEqualTo(expected.Sequence);
        await Assert.That(actual.EventId).IsEqualTo(expected.EventId);
        await Assert.That(actual.ActiveTasks.Count).IsEqualTo(expected.ActiveTasks.Count);
        for (int i = 0; i < expected.ActiveTasks.Count; i++)
        {
            await AssertTaskInfoEqualAsync(actual.ActiveTasks[i], expected.ActiveTasks[i]).ConfigureAwait(false);
        }
    }

    private static async Task AssertTaskInfoEqualAsync(BackgroundTaskInfo actual, BackgroundTaskInfo expected)
    {
        await Assert.That(actual.TaskId).IsEqualTo(expected.TaskId);
        await Assert.That(actual.Status).IsEqualTo(expected.Status);
        await Assert.That(actual.Kind).IsEqualTo(expected.Kind);
        await Assert.That(actual.Description).IsEqualTo(expected.Description);
        await Assert.That(actual.ToolUseId).IsEqualTo(expected.ToolUseId);
        await Assert.That(actual.StartedAtUtc?.UtcTicks).IsEqualTo(expected.StartedAtUtc?.UtcTicks);
        await Assert.That(actual.StartedAtUtc?.Offset).IsEqualTo(expected.StartedAtUtc?.Offset);
        await Assert.That(actual.CompletedAtUtc?.UtcTicks).IsEqualTo(expected.CompletedAtUtc?.UtcTicks);
        await Assert.That(actual.CompletedAtUtc?.Offset).IsEqualTo(expected.CompletedAtUtc?.Offset);
        await Assert.That(actual.Summary).IsEqualTo(expected.Summary);
    }
}
