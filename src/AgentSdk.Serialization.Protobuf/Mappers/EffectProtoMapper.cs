using System.Buffers;
using System.Runtime.InteropServices;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Serialization.Protobuf.Effects;
using AgentSdk.Serialization.Protobuf.Generated.Effect.V1;
using Google.Protobuf;
using Google.Protobuf.Collections;

namespace AgentSdk.Serialization.Protobuf.Mappers;

internal static class EffectProtoMapper
{
    internal static byte[] SerializeEnvelope(EffectWireEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        EnvelopeSizes sizes = ComputeEnvelopeSizes(envelope);
        byte[] buffer = new byte[sizes.TotalSize];
        WriteEnvelope(buffer, envelope, in sizes);
        return buffer;
    }

    internal static void SerializeEnvelope(EffectWireEnvelope envelope, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(writer);
        EnvelopeSizes sizes = ComputeEnvelopeSizes(envelope);
        Span<byte> destination = writer.GetSpan(sizes.TotalSize);
        WriteEnvelope(destination[..sizes.TotalSize], envelope, in sizes);
        writer.Advance(sizes.TotalSize);
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly struct EnvelopeSizes
    {
        public readonly int EffectIdBytes;
        public readonly int IdempotencyKeyBytes;
        public readonly int RootRunIdBytes;
        public readonly int PreferredWorkerIdBytes;
        public readonly int PreferredAccountIdBytes;
        public readonly int RequiredProviderBytes;
        public readonly int CacheWarmTsBodySize;
        public readonly long CacheWarmUtcTicks;
        public readonly int CacheWarmOffsetMinutes;
        public readonly int PayloadTag;
        public readonly int PayloadBodySize;
        public readonly int TotalSize;

        public EnvelopeSizes(
            int effectIdBytes,
            int idempotencyKeyBytes,
            int rootRunIdBytes,
            int preferredWorkerIdBytes,
            int preferredAccountIdBytes,
            int requiredProviderBytes,
            int cacheWarmTsBodySize,
            long cacheWarmUtcTicks,
            int cacheWarmOffsetMinutes,
            int payloadTag,
            int payloadBodySize,
            int totalSize)
        {
            EffectIdBytes = effectIdBytes;
            IdempotencyKeyBytes = idempotencyKeyBytes;
            RootRunIdBytes = rootRunIdBytes;
            PreferredWorkerIdBytes = preferredWorkerIdBytes;
            PreferredAccountIdBytes = preferredAccountIdBytes;
            RequiredProviderBytes = requiredProviderBytes;
            CacheWarmTsBodySize = cacheWarmTsBodySize;
            CacheWarmUtcTicks = cacheWarmUtcTicks;
            CacheWarmOffsetMinutes = cacheWarmOffsetMinutes;
            PayloadTag = payloadTag;
            PayloadBodySize = payloadBodySize;
            TotalSize = totalSize;
        }
    }

    private static EnvelopeSizes ComputeEnvelopeSizes(EffectWireEnvelope envelope)
    {
        int effectIdBytes = ProtoPrimitives.GetUtf8ByteCount(envelope.EffectId);
        int idemBytes = ProtoPrimitives.GetUtf8ByteCount(envelope.IdempotencyKey);
        int rootRunBytes = ProtoPrimitives.GetUtf8ByteCount(envelope.RootRunId.Value);
        int workerBytes = envelope.PreferredWorkerId is { } w ? ProtoPrimitives.GetUtf8ByteCount(w.Value) : 0;
        int accountBytes = envelope.PreferredAccountId is { } a ? ProtoPrimitives.GetUtf8ByteCount(a.Value) : 0;
        int providerBytes = envelope.RequiredProvider is { } p ? ProtoPrimitives.GetUtf8ByteCount(p.Value) : 0;

        int size = ComputeEnvelopeHeaderSize(envelope, effectIdBytes, idemBytes, rootRunBytes, workerBytes, accountBytes, providerBytes);
        long warmTicks = 0;
        int warmOffset = 0;
        int warmBody = 0;
        if (envelope.CacheWarmUntilUtc is { } warm)
        {
            warmTicks = warm.UtcTicks;
            warmOffset = (int)warm.Offset.TotalMinutes;
            warmBody = ProtoPrimitives.ComputeTimestampSize(warmTicks, warmOffset);
            size += 3 + 2 + CodedOutputStream.ComputeLengthSize(warmBody) + warmBody;
        }

        int payloadTag = 0;
        int payloadBodySize = ComputeEffectPayloadSize(envelope, ref payloadTag);
        if (payloadTag != 0)
        {
            size += 2 + CodedOutputStream.ComputeLengthSize(payloadBodySize) + payloadBodySize;
        }

        return new EnvelopeSizes(
            effectIdBytes, idemBytes, rootRunBytes, workerBytes, accountBytes, providerBytes,
            warmBody, warmTicks, warmOffset, payloadTag, payloadBodySize, size);
    }

    private static int ComputeEnvelopeHeaderSize(
        EffectWireEnvelope envelope,
        int effectIdBytes,
        int idemBytes,
        int rootRunBytes,
        int workerBytes,
        int accountBytes,
        int providerBytes)
    {
        int size = ProtoPrimitives.ComputeStringFieldSize(1, effectIdBytes)
            + ProtoPrimitives.ComputeStringFieldSize(1, idemBytes)
            + ProtoPrimitives.ComputeStringFieldSize(1, rootRunBytes)
            + ProtoPrimitives.ComputeVarintFieldSize(1, unchecked((ulong)envelope.PriorityLane))
            + ProtoPrimitives.ComputeVarintFieldSize(1, unchecked((ulong)envelope.RoutingMode))
            + (envelope.PreferredWorkerId.HasValue ? 2 + ProtoPrimitives.ComputeStringFieldSize(1, workerBytes) : 0)
            + (envelope.PreferredAccountId.HasValue ? 2 + ProtoPrimitives.ComputeStringFieldSize(1, accountBytes) : 0)
            + (envelope.RequiredProvider.HasValue ? 2 + ProtoPrimitives.ComputeStringFieldSize(1, providerBytes) : 0)
            + ProtoPrimitives.ComputeVarintFieldSize(1, unchecked((ulong)envelope.MaxDeliver))
            + ProtoPrimitives.ComputeVarintFieldSize(2, unchecked((ulong)envelope.AckWaitMs));

        for (int i = 0; i < envelope.FallbackProviders.Count; i++)
        {
            int len = ProtoPrimitives.GetUtf8ByteCount(envelope.FallbackProviders[i].Value);
            size += 1 + CodedOutputStream.ComputeLengthSize(len) + len;
        }

        size += ComputeRepeatedStringsSize(envelope.PlacementTags);
        size += ComputeRepeatedStringsSize(envelope.RequiredHostCapabilities);
        return size;
    }

    private static int ComputeRepeatedStringsSize(IReadOnlyList<string> values)
    {
        int size = 0;
        for (int i = 0; i < values.Count; i++)
        {
            int len = ProtoPrimitives.GetUtf8ByteCount(values[i]);
            size += 1 + CodedOutputStream.ComputeLengthSize(len) + len;
        }

        return size;
    }

    private static int ComputeEffectPayloadSize(EffectWireEnvelope envelope, ref int payloadTag)
    {
        switch (envelope.Kind)
        {
            case EffectWireKind.Unspecified:
                payloadTag = 0;
                return 0;
            case EffectWireKind.SpawnAgent:
                SpawnAgentWireEffect spawn = envelope.SpawnAgent ?? throw MissingPayload(envelope.Kind);
                payloadTag = 19;
                return ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(spawn.AgentSlug))
                    + ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(spawn.StateId))
                    + (spawn.PromptTemplate is not null ? 2 + ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(spawn.PromptTemplate)) : 0);
            case EffectWireKind.EvaluateGate:
                EvaluateGateWireEffect gate = envelope.EvaluateGate ?? throw MissingPayload(envelope.Kind);
                payloadTag = 20;
                return ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(gate.GateName))
                    + ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(gate.StateId));
            case EffectWireKind.ParkForHuman:
                ParkForHumanWireEffect park = envelope.ParkForHuman ?? throw MissingPayload(envelope.Kind);
                payloadTag = 21;
                return ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(park.Reason))
                    + (park.ResumeStateId is not null ? 2 + ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(park.ResumeStateId)) : 0);
            case EffectWireKind.Escalate:
                EscalateWireEffect escalate = envelope.Escalate ?? throw MissingPayload(envelope.Kind);
                payloadTag = 22;
                return ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(escalate.Reason))
                    + (escalate.StateId is not null ? 2 + ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(escalate.StateId)) : 0);
            case EffectWireKind.CompleteRun:
                CompleteRunWireEffect complete = envelope.CompleteRun ?? throw MissingPayload(envelope.Kind);
                payloadTag = 23;
                return ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(complete.Outcome))
                    + (complete.StateId is not null ? 2 + ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(complete.StateId)) : 0);
            case EffectWireKind.CustomWork:
                CustomWorkWireEffect work = envelope.CustomWork ?? throw MissingPayload(envelope.Kind);
                payloadTag = 24;
                return ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(work.PayloadType))
                    + ProtoPrimitives.ComputeStringFieldSize(1, ProtoPrimitives.GetUtf8ByteCount(work.PayloadJson));
            default:
                throw new ArgumentOutOfRangeException(nameof(envelope), envelope.Kind, "Unsupported EffectWireKind value.");
        }
    }

    private static void WriteEnvelope(Span<byte> destination, EffectWireEnvelope envelope, in EnvelopeSizes sizes)
    {
        int offset = 0;
        ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x0A, envelope.EffectId, sizes.EffectIdBytes);
        ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x12, envelope.IdempotencyKey, sizes.IdempotencyKeyBytes);
        ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x1A, envelope.RootRunId.Value, sizes.RootRunIdBytes);
        ProtoPrimitives.WriteUInt64Field(destination, ref offset, 0x20, unchecked((ulong)envelope.PriorityLane));
        ProtoPrimitives.WriteUInt64Field(destination, ref offset, 0x28, unchecked((ulong)envelope.RoutingMode));
        WriteOptionalRoutingFields(destination, ref offset, envelope, in sizes);
        WriteRepeatedStrings(destination, ref offset, 0x6A, envelope.PlacementTags);
        WriteRepeatedStrings(destination, ref offset, 0x72, envelope.RequiredHostCapabilities);
        ProtoPrimitives.WriteUInt64Field(destination, ref offset, 0x78, unchecked((ulong)envelope.MaxDeliver));
        ProtoPrimitives.WriteUInt64Field(destination, ref offset, 0x80, 0x01, unchecked((ulong)envelope.AckWaitMs));

        if (envelope.CacheWarmUntilUtc.HasValue)
        {
            ProtoPrimitives.WriteBoolField(destination, ref offset, 0x88, 0x01, true);
            ProtoPrimitives.WriteTimestampSpanFieldSized(
                destination, ref offset, 0x92, 0x01,
                sizes.CacheWarmUtcTicks, sizes.CacheWarmOffsetMinutes, sizes.CacheWarmTsBodySize);
        }

        if (sizes.PayloadTag != 0)
        {
            WriteEffectPayload(destination, ref offset, envelope, sizes.PayloadTag, sizes.PayloadBodySize);
        }
    }

    private static void WriteOptionalRoutingFields(
        Span<byte> destination,
        ref int offset,
        EffectWireEnvelope envelope,
        in EnvelopeSizes sizes)
    {
        if (envelope.PreferredWorkerId is { } workerId)
        {
            ProtoPrimitives.WriteBoolField(destination, ref offset, 0x30, true);
            ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x3A, workerId.Value, sizes.PreferredWorkerIdBytes);
        }

        if (envelope.PreferredAccountId is { } accountId)
        {
            ProtoPrimitives.WriteBoolField(destination, ref offset, 0x40, true);
            ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x4A, accountId.Value, sizes.PreferredAccountIdBytes);
        }

        if (envelope.RequiredProvider is { } requiredProvider)
        {
            ProtoPrimitives.WriteBoolField(destination, ref offset, 0x50, true);
            ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x5A, requiredProvider.Value, sizes.RequiredProviderBytes);
        }

        for (int i = 0; i < envelope.FallbackProviders.Count; i++)
        {
            string val = envelope.FallbackProviders[i].Value;
            ProtoPrimitives.WriteRepeatedStringField(destination, ref offset, 0x62, val, ProtoPrimitives.GetUtf8ByteCount(val));
        }
    }

    private static void WriteRepeatedStrings(Span<byte> destination, ref int offset, byte tag, IReadOnlyList<string> values)
    {
        for (int i = 0; i < values.Count; i++)
        {
            string val = values[i];
            ProtoPrimitives.WriteRepeatedStringField(destination, ref offset, tag, val, ProtoPrimitives.GetUtf8ByteCount(val));
        }
    }

    private static void WriteEffectPayload(Span<byte> destination, ref int offset, EffectWireEnvelope envelope, int payloadTag, int payloadBodySize)
    {
        destination[offset++] = (byte)(((payloadTag << 3) | 2) & 0x7F | 0x80);
        destination[offset++] = 0x01;
        ProtoPrimitives.WriteVarint(destination, ref offset, (ulong)payloadBodySize);

        switch (envelope.Kind)
        {
            case EffectWireKind.SpawnAgent:
                SpawnAgentWireEffect spawn = envelope.SpawnAgent!;
                ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x0A, spawn.AgentSlug, ProtoPrimitives.GetUtf8ByteCount(spawn.AgentSlug));
                ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x12, spawn.StateId, ProtoPrimitives.GetUtf8ByteCount(spawn.StateId));
                if (spawn.PromptTemplate is not null)
                {
                    ProtoPrimitives.WriteBoolField(destination, ref offset, 0x18, true);
                    ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x22, spawn.PromptTemplate, ProtoPrimitives.GetUtf8ByteCount(spawn.PromptTemplate));
                }

                break;
            case EffectWireKind.EvaluateGate:
                EvaluateGateWireEffect gate = envelope.EvaluateGate!;
                ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x0A, gate.GateName, ProtoPrimitives.GetUtf8ByteCount(gate.GateName));
                ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x12, gate.StateId, ProtoPrimitives.GetUtf8ByteCount(gate.StateId));
                break;
            case EffectWireKind.ParkForHuman:
                ParkForHumanWireEffect park = envelope.ParkForHuman!;
                ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x0A, park.Reason, ProtoPrimitives.GetUtf8ByteCount(park.Reason));
                if (park.ResumeStateId is not null)
                {
                    ProtoPrimitives.WriteBoolField(destination, ref offset, 0x10, true);
                    ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x1A, park.ResumeStateId, ProtoPrimitives.GetUtf8ByteCount(park.ResumeStateId));
                }

                break;
            case EffectWireKind.Escalate:
                EscalateWireEffect escalate = envelope.Escalate!;
                ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x0A, escalate.Reason, ProtoPrimitives.GetUtf8ByteCount(escalate.Reason));
                if (escalate.StateId is not null)
                {
                    ProtoPrimitives.WriteBoolField(destination, ref offset, 0x10, true);
                    ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x1A, escalate.StateId, ProtoPrimitives.GetUtf8ByteCount(escalate.StateId));
                }

                break;
            case EffectWireKind.CompleteRun:
                CompleteRunWireEffect complete = envelope.CompleteRun!;
                ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x0A, complete.Outcome, ProtoPrimitives.GetUtf8ByteCount(complete.Outcome));
                if (complete.StateId is not null)
                {
                    ProtoPrimitives.WriteBoolField(destination, ref offset, 0x10, true);
                    ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x1A, complete.StateId, ProtoPrimitives.GetUtf8ByteCount(complete.StateId));
                }

                break;
            case EffectWireKind.CustomWork:
                CustomWorkWireEffect work = envelope.CustomWork!;
                ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x0A, work.PayloadType, ProtoPrimitives.GetUtf8ByteCount(work.PayloadType));
                ProtoPrimitives.WriteStringFieldSized(destination, ref offset, 0x12, work.PayloadJson, ProtoPrimitives.GetUtf8ByteCount(work.PayloadJson));
                break;
        }
    }

    internal static EffectWireEnvelope DeserializeEnvelope(ReadOnlySpan<byte> payload)
    {
        EffectEnvelopeProto proto = EffectEnvelopeProto.Parser.ParseFrom(payload);
        EffectWireKind kind = ExtractEffectPayload(proto, payload, out SpawnAgentWireEffect? spawn, out EvaluateGateWireEffect? gate,
            out ParkForHumanWireEffect? park, out EscalateWireEffect? escalate, out CompleteRunWireEffect? complete, out CustomWorkWireEffect? work);

        return new EffectWireEnvelope
        {
            EffectId = proto.EffectId,
            IdempotencyKey = proto.IdempotencyKey,
            RootRunId = new RunId(proto.RootRunId),
            PriorityLane = proto.PriorityLane,
            RoutingMode = proto.RoutingMode,
            PreferredWorkerId = proto.HasPreferredWorkerId ? new WorkerId(proto.PreferredWorkerId) : null,
            PreferredAccountId = proto.HasPreferredAccountId ? new AccountId(proto.PreferredAccountId) : null,
            RequiredProvider = proto.HasRequiredProvider ? new AgentProviderId(proto.RequiredProvider) : null,
            FallbackProviders = ReadProviders(proto.FallbackProviders),
            PlacementTags = ReadStrings(proto.PlacementTags),
            RequiredHostCapabilities = ReadStrings(proto.RequiredHostCapabilities),
            MaxDeliver = proto.MaxDeliver,
            AckWaitMs = proto.AckWaitMs,
            CacheWarmUntilUtc = proto.HasCacheWarmUntil && proto.CacheWarmUntil is not null
                ? FromTimestamp(proto.CacheWarmUntil)
                : null,
            Kind = kind,
            SpawnAgent = spawn,
            EvaluateGate = gate,
            ParkForHuman = park,
            Escalate = escalate,
            CompleteRun = complete,
            CustomWork = work,
        };
    }

    private static EffectWireKind ExtractEffectPayload(
        EffectEnvelopeProto proto,
        ReadOnlySpan<byte> payload,
        out SpawnAgentWireEffect? spawnAgent,
        out EvaluateGateWireEffect? evaluateGate,
        out ParkForHumanWireEffect? parkForHuman,
        out EscalateWireEffect? escalate,
        out CompleteRunWireEffect? completeRun,
        out CustomWorkWireEffect? customWork)
    {
        spawnAgent = null;
        evaluateGate = null;
        parkForHuman = null;
        escalate = null;
        completeRun = null;
        customWork = null;

        switch (proto.EffectCase)
        {
            case EffectEnvelopeProto.EffectOneofCase.None:
                if (ProtoPrimitives.FindFirstUnknownFieldNumber(payload, maxKnownFieldNumber: 24) is { } fieldNumber)
                {
                    ProtoPrimitives.RecordUnknownEvent($"effect:field_{fieldNumber}");
                }

                return EffectWireKind.Unspecified;
            case EffectEnvelopeProto.EffectOneofCase.SpawnAgent:
                spawnAgent = new SpawnAgentWireEffect(
                    proto.SpawnAgent.AgentSlug,
                    proto.SpawnAgent.StateId,
                    proto.SpawnAgent.HasPromptTemplate ? proto.SpawnAgent.PromptTemplate : null);
                return EffectWireKind.SpawnAgent;
            case EffectEnvelopeProto.EffectOneofCase.EvaluateGate:
                evaluateGate = new EvaluateGateWireEffect(proto.EvaluateGate.GateName, proto.EvaluateGate.StateId);
                return EffectWireKind.EvaluateGate;
            case EffectEnvelopeProto.EffectOneofCase.ParkForHuman:
                parkForHuman = new ParkForHumanWireEffect(
                    proto.ParkForHuman.Reason,
                    proto.ParkForHuman.HasResumeStateId ? proto.ParkForHuman.ResumeStateId : null);
                return EffectWireKind.ParkForHuman;
            case EffectEnvelopeProto.EffectOneofCase.Escalate:
                escalate = new EscalateWireEffect(
                    proto.Escalate.Reason,
                    proto.Escalate.HasStateId ? proto.Escalate.StateId : null);
                return EffectWireKind.Escalate;
            case EffectEnvelopeProto.EffectOneofCase.CompleteRun:
                completeRun = new CompleteRunWireEffect(
                    proto.CompleteRun.Outcome,
                    proto.CompleteRun.HasStateId ? proto.CompleteRun.StateId : null);
                return EffectWireKind.CompleteRun;
            case EffectEnvelopeProto.EffectOneofCase.CustomWork:
                customWork = new CustomWorkWireEffect(proto.CustomWork.PayloadType, proto.CustomWork.PayloadJson);
                return EffectWireKind.CustomWork;
            default:
                ProtoPrimitives.RecordUnknownEvent($"effect:{proto.EffectCase}");
                return EffectWireKind.Unspecified;
        }
    }

    internal static byte[] SerializeResult(EffectWireResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return BuildResultProto(result).ToByteArray();
    }

    internal static void SerializeResult(EffectWireResult result, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(writer);
        BuildResultProto(result).WriteTo(writer);
    }

    private static EffectResultProto BuildResultProto(EffectWireResult result)
    {
        EffectResultProto proto = new()
        {
            EffectId = result.EffectId,
            IdempotencyKey = result.IdempotencyKey,
            Succeeded = result.Succeeded,
            CompletedAt = ToTimestamp(result.CompletedAtUtc),
        };

        if (result.OutputJson is not null)
        {
            proto.HasOutputJson = true;
            proto.OutputJson = result.OutputJson;
        }

        if (result.ErrorMessage is not null)
        {
            proto.HasErrorMessage = true;
            proto.ErrorMessage = result.ErrorMessage;
        }

        foreach (GateFindingWireItem finding in result.Findings)
        {
            proto.Findings.Add(ToProtoFinding(finding));
        }

        return proto;
    }

    internal static EffectWireResult DeserializeResult(ReadOnlySpan<byte> payload)
    {
        EffectResultProto proto = EffectResultProto.Parser.ParseFrom(payload);

        return new EffectWireResult
        {
            EffectId = proto.EffectId,
            IdempotencyKey = proto.IdempotencyKey,
            Succeeded = proto.Succeeded,
            OutputJson = proto.HasOutputJson ? proto.OutputJson : null,
            ErrorMessage = proto.HasErrorMessage ? proto.ErrorMessage : null,
            CompletedAtUtc = proto.CompletedAt is null ? DateTimeOffset.MinValue : FromTimestamp(proto.CompletedAt),
            Findings = ReadFindings(proto.Findings),
        };
    }

    private static GateFindingProto ToProtoFinding(GateFindingWireItem finding)
    {
        GateFindingProto proto = new()
        {
            Check = finding.Check,
            Severity = finding.Severity,
            Message = finding.Message,
        };

        if (finding.Path is not null)
        {
            proto.HasPath = true;
            proto.Path = finding.Path;
        }

        if (finding.Line is { } line)
        {
            proto.HasLine = true;
            proto.Line = line;
        }

        return proto;
    }

    private static EffectTimestampOffsetProto ToTimestamp(DateTimeOffset value) => new()
    {
        UtcTicks = value.UtcTicks,
        OffsetMinutes = (int)value.Offset.TotalMinutes,
    };

    private static DateTimeOffset FromTimestamp(EffectTimestampOffsetProto ts) =>
        new DateTimeOffset(ts.UtcTicks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(ts.OffsetMinutes));

    private static List<AgentProviderId> ReadProviders(RepeatedField<string> source)
    {
        if (source.Count == 0)
        {
            return [];
        }

        List<AgentProviderId> items = new(source.Count);
        foreach (string item in source)
        {
            items.Add(new AgentProviderId(item));
        }

        return items;
    }

    private static IReadOnlyList<string> ReadStrings(RepeatedField<string> source) =>
        source.Count == 0 ? [] : [.. source];

    private static List<GateFindingWireItem> ReadFindings(RepeatedField<GateFindingProto> source)
    {
        if (source.Count == 0)
        {
            return [];
        }

        List<GateFindingWireItem> items = new(source.Count);
        foreach (GateFindingProto finding in source)
        {
            items.Add(new GateFindingWireItem(
                finding.Check,
                finding.Severity,
                finding.Message,
                finding.HasPath ? finding.Path : null,
                finding.HasLine ? finding.Line : null));
        }

        return items;
    }

    private static ArgumentException MissingPayload(EffectWireKind kind) =>
        new($"EffectWireEnvelope with Kind '{kind}' must populate its matching payload property.", nameof(kind));
}
