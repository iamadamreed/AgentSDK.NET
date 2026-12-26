using System.Buffers;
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
        return BuildEnvelopeProto(envelope).ToByteArray();
    }

    internal static void SerializeEnvelope(EffectWireEnvelope envelope, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(writer);
        BuildEnvelopeProto(envelope).WriteTo(writer);
    }

    private static EffectEnvelopeProto BuildEnvelopeProto(EffectWireEnvelope envelope)
    {
        EffectEnvelopeProto proto = new()
        {
            EffectId = envelope.EffectId,
            IdempotencyKey = envelope.IdempotencyKey,
            RootRunId = envelope.RootRunId.Value,
            PriorityLane = envelope.PriorityLane,
            RoutingMode = envelope.RoutingMode,
            MaxDeliver = envelope.MaxDeliver,
            AckWaitMs = envelope.AckWaitMs,
        };

        ApplyOptionalEnvelopeFields(proto, envelope);
        ApplyEffectPayload(proto, envelope);
        return proto;
    }

    internal static EffectWireEnvelope DeserializeEnvelope(ReadOnlySpan<byte> payload)
    {
        EffectEnvelopeProto proto = EffectEnvelopeProto.Parser.ParseFrom(payload);
        EffectWireEnvelope envelope = new()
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
        };

        return WithEffectPayload(envelope, proto, payload);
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

    private static void ApplyOptionalEnvelopeFields(EffectEnvelopeProto proto, EffectWireEnvelope envelope)
    {
        if (envelope.PreferredWorkerId is { } workerId)
        {
            proto.HasPreferredWorkerId = true;
            proto.PreferredWorkerId = workerId.Value;
        }

        if (envelope.PreferredAccountId is { } accountId)
        {
            proto.HasPreferredAccountId = true;
            proto.PreferredAccountId = accountId.Value;
        }

        if (envelope.RequiredProvider is { } providerId)
        {
            proto.HasRequiredProvider = true;
            proto.RequiredProvider = providerId.Value;
        }

        foreach (AgentProviderId fallback in envelope.FallbackProviders)
        {
            proto.FallbackProviders.Add(fallback.Value);
        }

        foreach (string tag in envelope.PlacementTags)
        {
            proto.PlacementTags.Add(tag);
        }

        foreach (string capability in envelope.RequiredHostCapabilities)
        {
            proto.RequiredHostCapabilities.Add(capability);
        }

        if (envelope.CacheWarmUntilUtc is { } cacheWarmUntilUtc)
        {
            proto.HasCacheWarmUntil = true;
            proto.CacheWarmUntil = ToTimestamp(cacheWarmUntilUtc);
        }
    }

    private static void ApplyEffectPayload(EffectEnvelopeProto proto, EffectWireEnvelope envelope)
    {
        switch (envelope.Kind)
        {
            case EffectWireKind.Unspecified:
                break;
            case EffectWireKind.SpawnAgent:
                proto.SpawnAgent = ToProtoSpawnAgent(envelope.SpawnAgent ?? throw MissingPayload(envelope.Kind));
                break;
            case EffectWireKind.EvaluateGate:
                EvaluateGateWireEffect gate = envelope.EvaluateGate ?? throw MissingPayload(envelope.Kind);
                proto.EvaluateGate = new EvaluateGateEffectProto { GateName = gate.GateName, StateId = gate.StateId };
                break;
            case EffectWireKind.ParkForHuman:
                proto.ParkForHuman = ToProtoParkForHuman(envelope.ParkForHuman ?? throw MissingPayload(envelope.Kind));
                break;
            case EffectWireKind.Escalate:
                proto.Escalate = ToProtoEscalate(envelope.Escalate ?? throw MissingPayload(envelope.Kind));
                break;
            case EffectWireKind.CompleteRun:
                proto.CompleteRun = ToProtoCompleteRun(envelope.CompleteRun ?? throw MissingPayload(envelope.Kind));
                break;
            case EffectWireKind.CustomWork:
                CustomWorkWireEffect work = envelope.CustomWork ?? throw MissingPayload(envelope.Kind);
                proto.CustomWork = new CustomWorkEffectProto { PayloadType = work.PayloadType, PayloadJson = work.PayloadJson };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(envelope), envelope.Kind, "Unsupported EffectWireKind value.");
        }
    }

    private static EffectWireEnvelope WithEffectPayload(
        EffectWireEnvelope envelope,
        EffectEnvelopeProto proto,
        ReadOnlySpan<byte> payload) =>
        proto.EffectCase switch
        {
            EffectEnvelopeProto.EffectOneofCase.None => HandleNoneEffectCase(envelope, payload),
            EffectEnvelopeProto.EffectOneofCase.SpawnAgent => envelope with
            {
                Kind = EffectWireKind.SpawnAgent,
                SpawnAgent = new SpawnAgentWireEffect(
                    proto.SpawnAgent.AgentSlug,
                    proto.SpawnAgent.StateId,
                    proto.SpawnAgent.HasPromptTemplate ? proto.SpawnAgent.PromptTemplate : null),
            },
            EffectEnvelopeProto.EffectOneofCase.EvaluateGate => envelope with
            {
                Kind = EffectWireKind.EvaluateGate,
                EvaluateGate = new EvaluateGateWireEffect(proto.EvaluateGate.GateName, proto.EvaluateGate.StateId),
            },
            EffectEnvelopeProto.EffectOneofCase.ParkForHuman => envelope with
            {
                Kind = EffectWireKind.ParkForHuman,
                ParkForHuman = new ParkForHumanWireEffect(
                    proto.ParkForHuman.Reason,
                    proto.ParkForHuman.HasResumeStateId ? proto.ParkForHuman.ResumeStateId : null),
            },
            EffectEnvelopeProto.EffectOneofCase.Escalate => envelope with
            {
                Kind = EffectWireKind.Escalate,
                Escalate = new EscalateWireEffect(
                    proto.Escalate.Reason,
                    proto.Escalate.HasStateId ? proto.Escalate.StateId : null),
            },
            EffectEnvelopeProto.EffectOneofCase.CompleteRun => envelope with
            {
                Kind = EffectWireKind.CompleteRun,
                CompleteRun = new CompleteRunWireEffect(
                    proto.CompleteRun.Outcome,
                    proto.CompleteRun.HasStateId ? proto.CompleteRun.StateId : null),
            },
            EffectEnvelopeProto.EffectOneofCase.CustomWork => envelope with
            {
                Kind = EffectWireKind.CustomWork,
                CustomWork = new CustomWorkWireEffect(proto.CustomWork.PayloadType, proto.CustomWork.PayloadJson),
            },
            _ => HandleUnknownEffectCase(envelope, $"effect:{proto.EffectCase}"),
        };

    private static EffectWireEnvelope HandleNoneEffectCase(EffectWireEnvelope envelope, ReadOnlySpan<byte> payload)
    {
        int? unknownField = ProtoPrimitives.FindFirstUnknownFieldNumber(payload, maxKnownFieldNumber: 24);
        if (unknownField is { } fieldNumber)
        {
            return HandleUnknownEffectCase(envelope, $"effect:field_{fieldNumber}");
        }

        return envelope with { Kind = EffectWireKind.Unspecified };
    }

    private static EffectWireEnvelope HandleUnknownEffectCase(EffectWireEnvelope envelope, string discriminator)
    {
        ProtoPrimitives.RecordUnknownEvent(discriminator);
        return envelope with { Kind = EffectWireKind.Unspecified };
    }

    private static SpawnAgentEffectProto ToProtoSpawnAgent(SpawnAgentWireEffect effect)
    {
        SpawnAgentEffectProto proto = new() { AgentSlug = effect.AgentSlug, StateId = effect.StateId };
        if (effect.PromptTemplate is not null)
        {
            proto.HasPromptTemplate = true;
            proto.PromptTemplate = effect.PromptTemplate;
        }

        return proto;
    }

    private static ParkForHumanEffectProto ToProtoParkForHuman(ParkForHumanWireEffect effect)
    {
        ParkForHumanEffectProto proto = new() { Reason = effect.Reason };
        if (effect.ResumeStateId is not null)
        {
            proto.HasResumeStateId = true;
            proto.ResumeStateId = effect.ResumeStateId;
        }

        return proto;
    }

    private static EscalateEffectProto ToProtoEscalate(EscalateWireEffect effect)
    {
        EscalateEffectProto proto = new() { Reason = effect.Reason };
        if (effect.StateId is not null)
        {
            proto.HasStateId = true;
            proto.StateId = effect.StateId;
        }

        return proto;
    }

    private static CompleteRunEffectProto ToProtoCompleteRun(CompleteRunWireEffect effect)
    {
        CompleteRunEffectProto proto = new() { Outcome = effect.Outcome };
        if (effect.StateId is not null)
        {
            proto.HasStateId = true;
            proto.StateId = effect.StateId;
        }

        return proto;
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
