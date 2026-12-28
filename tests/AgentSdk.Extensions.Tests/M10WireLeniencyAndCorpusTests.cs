using System.Diagnostics.Metrics;
using System.Text.Json;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Serialization.Protobuf;
using AgentSdk.Serialization.Protobuf.Effects;
using Google.Protobuf;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Extensions.Tests;

public sealed class M10WireLeniencyAndCorpusTests
{
    private const string CorpusRelativePath = "tests/AgentSdk.Extensions.Tests/Fixtures/WireCorpus";
    private const string SessionProtoRelativePath = "src/AgentSdk.Serialization.Protobuf/Protos/agentsdk/session/v1/session.proto";

    private static readonly ProtobufAgentSerializer ProtoSerializer = ProtobufAgentSerializer.Default;

    [Test]
    public async Task Frozen_WireCorpus_Fixtures_RoundTrip_Losslessly()
    {
        string corpusDir = Path.Combine(FindRepositoryRoot(), CorpusRelativePath);

        string turnJson = await File.ReadAllTextAsync(Path.Combine(corpusDir, "v1_turn_event.json")).ConfigureAwait(false);
        AgentEvent turnEvt = JsonSerializer.Deserialize(turnJson, AgentSdkJsonContext.Default.AgentEvent)!;
        await Assert.That(turnEvt).IsTypeOf<TurnEvent>();
        byte[] turnBack = JsonSerializer.SerializeToUtf8Bytes(turnEvt, AgentSdkJsonContext.Default.AgentEvent);
        TurnEvent expectedTurn = (TurnEvent)turnEvt;
        TurnEvent actualTurn = (TurnEvent)JsonSerializer.Deserialize(turnBack, AgentSdkJsonContext.Default.AgentEvent)!;
        await Assert.That(actualTurn with { Errors = expectedTurn.Errors }).IsEqualTo(expectedTurn);
        await Assert.That(actualTurn.Errors ?? []).IsEquivalentTo(expectedTurn.Errors ?? []);

        string procJson = await File.ReadAllTextAsync(Path.Combine(corpusDir, "v1_agent_process_event.json")).ConfigureAwait(false);
        AgentEvent procEvt = JsonSerializer.Deserialize(procJson, AgentSdkJsonContext.Default.AgentEvent)!;
        await Assert.That(procEvt).IsTypeOf<AgentProcessEvent>();
        await Assert.That(((AgentProcessEvent)procEvt).ExitReason).IsEqualTo(ProcessExitReason.OutputLimitExceeded);

        string unknownJson = await File.ReadAllTextAsync(Path.Combine(corpusDir, "v1_unknown_event.json")).ConfigureAwait(false);
        AgentEvent unknownEvt = JsonSerializer.Deserialize(unknownJson, AgentSdkJsonContext.Default.AgentEvent)!;
        await Assert.That(unknownEvt).IsTypeOf<UnknownAgentEvent>();
        UnknownAgentEvent roundTrippedUnknown = (UnknownAgentEvent)ProtoSerializer.Deserialize<AgentEvent>(
            ProtoSerializer.Serialize<AgentEvent>(unknownEvt).Span);
        await Assert.That(roundTrippedUnknown.RawDiscriminator).IsEqualTo("future_v2_event");
        await Assert.That(roundTrippedUnknown.RawPayloadJson).IsEqualTo("{\"feature\":\"streaming_canvas\"}");

        string snapJson = await File.ReadAllTextAsync(Path.Combine(corpusDir, "v1_session_snapshot.json")).ConfigureAwait(false);
        SessionSnapshot snapshot = JsonSerializer.Deserialize(snapJson, AgentSdkJsonContext.Default.SessionSnapshot)!;
        await Assert.That(snapshot.SessionId.Value).IsEqualTo("sess-corpus-01");
        await Assert.That(snapshot.WorkerEpoch).IsEqualTo(2UL);
    }

    [Test]
    public async Task Protobuf_Unknown_Oneof_And_Missing_Payload_Decode_Leniently_To_UnknownAgentEvent()
    {
        long unknownCount = 0;
        using MeterListener listener = CreateUnknownEventListener(() => Interlocked.Increment(ref unknownCount));

        byte[] unknownOneof = BuildEnvelopeWithHeader("sess-pb-1", 55, "j1", "evt-pb-55");
        using (MemoryStream ms = new())
        {
            await ms.WriteAsync(unknownOneof).ConfigureAwait(false);
            using (CodedOutputStream cos = new(ms, leaveOpen: true))
            {
                cos.WriteTag(99, WireFormat.WireType.LengthDelimited);
                cos.WriteString("future-payload-v2");
                cos.Flush();
            }

            AgentEvent decoded = ProtoSerializer.Deserialize<AgentEvent>(ms.ToArray());
            await Assert.That(decoded).IsTypeOf<UnknownAgentEvent>();
            UnknownAgentEvent unknown = (UnknownAgentEvent)decoded;
            await Assert.That(unknown.RawDiscriminator).IsEqualTo("protobuf:field_99");
            await Assert.That(unknown.RawPayloadJson).Contains("base64");
            await Assert.That(unknown.SessionId.Value).IsEqualTo("sess-pb-1");
            await Assert.That(unknown.Sequence).IsEqualTo(55UL);
        }

        byte[] emptyPayload = BuildEnvelopeWithHeader("sess-pb-2", 56, "j1", "evt-pb-56");
        AgentEvent emptyDecoded = ProtoSerializer.Deserialize<AgentEvent>(emptyPayload);
        await Assert.That(emptyDecoded).IsTypeOf<UnknownAgentEvent>();
        await Assert.That(((UnknownAgentEvent)emptyDecoded).RawDiscriminator).IsEqualTo("protobuf:payload_none");
        await Assert.That(Volatile.Read(ref unknownCount)).IsGreaterThanOrEqualTo(2L);
    }

    [Test]
    public async Task Protobuf_Unknown_Enum_Values_And_Effect_Oneof_Decode_Leniently()
    {
        long unknownCount = 0;
        using MeterListener listener = CreateUnknownEventListener(() => Interlocked.Increment(ref unknownCount));

        byte[] procEnvelope = BuildAgentProcessEnvelopeWithExitReason(exitReasonWireValue: 99);
        AgentProcessEvent decodedProc = (AgentProcessEvent)ProtoSerializer.Deserialize<AgentEvent>(procEnvelope);
        await Assert.That(decodedProc.ExitReason).IsEqualTo(ProcessExitReason.Normal);

        byte[] snapshotBytes = BuildSnapshotWithState(stateWireValue: 99);
        SessionSnapshot decodedSnap = ProtoSerializer.Deserialize<SessionSnapshot>(snapshotBytes);
        await Assert.That(decodedSnap.State).IsEqualTo(SessionState.Unspecified);

        byte[] turnResultBytes = BuildTurnResultWithOutcome(outcomeWireValue: 99);
        TurnResult decodedResult = ProtoSerializer.Deserialize<TurnResult>(turnResultBytes);
        await Assert.That(decodedResult.Outcome).IsEqualTo(TurnOutcome.Unspecified);

        byte[] unknownEffectBytes = BuildEffectEnvelopeWithUnknownField(fieldNumber: 99);
        EffectWireEnvelope decodedEffect = ProtoSerializer.Deserialize<EffectWireEnvelope>(unknownEffectBytes);
        await Assert.That(decodedEffect.Kind).IsEqualTo(EffectWireKind.Unspecified);

        await Assert.That(Volatile.Read(ref unknownCount)).IsGreaterThanOrEqualTo(4L);
    }

    [Test]
    public async Task SessionProto_Preserves_ProcessExitReason_Wire_Numbers()
    {
        string protoPath = Path.Combine(FindRepositoryRoot(), SessionProtoRelativePath);
        string content = await File.ReadAllTextAsync(protoPath).ConfigureAwait(false);
        await Assert.That(content).Contains("PROCESS_EXIT_REASON_PROTO_NORMAL = 0;");
        await Assert.That(content).Contains("PROCESS_EXIT_REASON_PROTO_OUTPUT_LIMIT_EXCEEDED = 10;");
        await Assert.That(content).Contains("UnknownEventPayloadProto unknown_event = 22;");
    }

    private static byte[] BuildEnvelopeWithHeader(
        string sessionId,
        ulong sequence,
        string journalEpoch,
        string eventId)
    {
        using MemoryStream ms = new();
        using (CodedOutputStream cos = new(ms, leaveOpen: true))
        {
            cos.WriteTag(1, WireFormat.WireType.LengthDelimited);
            cos.WriteString(sessionId);
            cos.WriteTag(2, WireFormat.WireType.Varint);
            cos.WriteUInt64(sequence);
            cos.WriteTag(3, WireFormat.WireType.LengthDelimited);
            cos.WriteString(journalEpoch);
            cos.WriteTag(9, WireFormat.WireType.LengthDelimited);
            cos.WriteString(eventId);
            cos.Flush();
        }

        return ms.ToArray();
    }

    private static byte[] BuildAgentProcessEnvelopeWithExitReason(int exitReasonWireValue)
    {
        byte[] payloadBytes;
        using (MemoryStream inner = new())
        {
            using (CodedOutputStream cos = new(inner, leaveOpen: true))
            {
                cos.WriteTag(1, WireFormat.WireType.LengthDelimited);
                cos.WriteString("exited");
                cos.WriteTag(6, WireFormat.WireType.Varint);
                cos.WriteInt32(exitReasonWireValue);
                cos.Flush();
            }

            payloadBytes = inner.ToArray();
        }

        byte[] header = BuildEnvelopeWithHeader("sess-enum", 1, "j1", "evt-enum");
        using MemoryStream outer = new();
        outer.Write(header);
        using (CodedOutputStream cos = new(outer, leaveOpen: true))
        {
            cos.WriteTag(19, WireFormat.WireType.LengthDelimited);
            cos.WriteBytes(ByteString.CopyFrom(payloadBytes));
            cos.Flush();
        }

        return outer.ToArray();
    }

    private static byte[] BuildSnapshotWithState(int stateWireValue)
    {
        using MemoryStream ms = new();
        using (CodedOutputStream cos = new(ms, leaveOpen: true))
        {
            cos.WriteTag(1, WireFormat.WireType.LengthDelimited);
            cos.WriteString("sess-snap-enum");
            cos.WriteTag(2, WireFormat.WireType.LengthDelimited);
            cos.WriteString("claude");
            cos.WriteTag(6, WireFormat.WireType.Varint);
            cos.WriteInt32(stateWireValue);
            cos.Flush();
        }

        return ms.ToArray();
    }

    private static byte[] BuildTurnResultWithOutcome(int outcomeWireValue)
    {
        using MemoryStream ms = new();
        using (CodedOutputStream cos = new(ms, leaveOpen: true))
        {
            cos.WriteTag(1, WireFormat.WireType.LengthDelimited);
            cos.WriteString("sess-turn-enum");
            cos.WriteTag(2, WireFormat.WireType.LengthDelimited);
            cos.WriteString("turn-1");
            cos.WriteTag(3, WireFormat.WireType.LengthDelimited);
            cos.WriteString("send-1");
            cos.WriteTag(4, WireFormat.WireType.Varint);
            cos.WriteInt32(outcomeWireValue);
            cos.WriteTag(5, WireFormat.WireType.LengthDelimited);
            cos.WriteString("ok");
            cos.Flush();
        }

        return ms.ToArray();
    }

    private static byte[] BuildEffectEnvelopeWithUnknownField(int fieldNumber)
    {
        using MemoryStream ms = new();
        using (CodedOutputStream cos = new(ms, leaveOpen: true))
        {
            cos.WriteTag(1, WireFormat.WireType.LengthDelimited);
            cos.WriteString("eff-unknown-1");
            cos.WriteTag(2, WireFormat.WireType.LengthDelimited);
            cos.WriteString("idem-unknown-1");
            cos.WriteTag(3, WireFormat.WireType.LengthDelimited);
            cos.WriteString("run-unknown-1");
            cos.WriteTag(fieldNumber, WireFormat.WireType.LengthDelimited);
            cos.WriteString("future-effect-payload");
            cos.Flush();
        }

        return ms.ToArray();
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

        throw new DirectoryNotFoundException($"Could not locate repository root from '{AppContext.BaseDirectory}'.");
    }
}
