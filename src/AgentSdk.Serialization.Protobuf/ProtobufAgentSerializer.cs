using System.Buffers;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Serialization.Protobuf.Effects;
using AgentSdk.Serialization.Protobuf.Mappers;

namespace AgentSdk.Serialization.Protobuf;

/// <summary>
/// Zero-reflection, NativeAOT-safe <see cref="IAgentSerializer"/> backed by Protobuf v3 wire schemas.
/// </summary>
public sealed class ProtobufAgentSerializer : IAgentSerializer
{
    /// <summary>The default MIME content type produced by this serializer.</summary>
    public const string DefaultContentType = "application/x-protobuf";

    /// <summary>The default wire schema version emitted by this serializer.</summary>
    public const string DefaultSchemaVersion = "agentsdk.protobuf.v1";

    /// <summary>Gets the shared default <see cref="ProtobufAgentSerializer"/> instance.</summary>
    public static ProtobufAgentSerializer Default { get; } = new();

    /// <inheritdoc cref="IAgentSerializer.ContentType" />
    public string ContentType => DefaultContentType;

    /// <inheritdoc cref="IAgentSerializer.SchemaVersion" />
    public string SchemaVersion => DefaultSchemaVersion;

    /// <inheritdoc cref="IAgentSerializer.Serialize{T}(T)" />
    public ReadOnlyMemory<byte> Serialize<T>(T value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        return Dispatch<T>.Serialize(value);
    }

    /// <inheritdoc cref="IAgentSerializer.Serialize{T}(T, IBufferWriter{byte})" />
    public void Serialize<T>(T value, IBufferWriter<byte> writer)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        ArgumentNullException.ThrowIfNull(writer);
        Dispatch<T>.SerializeTo(value, writer);
    }

    /// <inheritdoc cref="IAgentSerializer.Deserialize{T}(ReadOnlySpan{byte})" />
    public T Deserialize<T>(ReadOnlySpan<byte> payload) => Dispatch<T>.Deserialize(payload);

    private enum DispatchKind
    {
        Dynamic = 0,
        AgentEvent = 1,
        AgentEventSubtype = 2,
        SessionSnapshot = 3,
        SessionSummary = 4,
        SessionSummaryReadOnlyList = 5,
        SessionSummaryList = 6,
        SessionFilter = 7,
        TurnResult = 8,
        TurnUsage = 9,
        PendingInteraction = 10,
        InteractionResolution = 11,
        WorkerNodeInfo = 12,
        EffectWireEnvelope = 13,
        EffectWireResult = 14,
        Unsupported = 15,
    }

    private static class Dispatch<T>
    {
        private static readonly DispatchKind Kind = ResolveKind();

        public static ReadOnlyMemory<byte> Serialize(T value) => Kind switch
        {
            DispatchKind.AgentEvent or DispatchKind.AgentEventSubtype =>
                SessionEventProtoMapper.SerializeEvent((AgentEvent)(object)value!),
            DispatchKind.SessionSnapshot =>
                SessionModelProtoMapper.SerializeSnapshot((SessionSnapshot)(object)value!),
            DispatchKind.SessionSummary =>
                SessionModelProtoMapper.SerializeSummary((SessionSummary)(object)value!),
            DispatchKind.SessionSummaryReadOnlyList or DispatchKind.SessionSummaryList =>
                SessionModelProtoMapper.SerializeSummaryList((IReadOnlyList<SessionSummary>)(object)value!),
            DispatchKind.SessionFilter =>
                SessionModelProtoMapper.SerializeFilter((SessionFilter)(object)value!),
            DispatchKind.TurnResult =>
                SessionModelProtoMapper.SerializeTurnResult((TurnResult)(object)value!),
            DispatchKind.TurnUsage =>
                SessionModelProtoMapper.SerializeTurnUsage((TurnUsage)(object)value!),
            DispatchKind.PendingInteraction =>
                SessionModelProtoMapper.SerializePendingInteraction((PendingInteraction)(object)value!),
            DispatchKind.InteractionResolution =>
                SessionModelProtoMapper.SerializeInteractionResolution((InteractionResolution)(object)value!),
            DispatchKind.WorkerNodeInfo =>
                SessionModelProtoMapper.SerializeWorkerNodeInfo((WorkerNodeInfo)(object)value!),
            DispatchKind.EffectWireEnvelope =>
                EffectProtoMapper.SerializeEnvelope((EffectWireEnvelope)(object)value!),
            DispatchKind.EffectWireResult =>
                EffectProtoMapper.SerializeResult((EffectWireResult)(object)value!),
            DispatchKind.Dynamic => SerializeDynamic(value!),
            _ => throw new NotSupportedException(
                $"ProtobufAgentSerializer does not support serializing type '{typeof(T).FullName}'."),
        };

        public static void SerializeTo(T value, IBufferWriter<byte> writer)
        {
            switch (Kind)
            {
                case DispatchKind.AgentEvent:
                case DispatchKind.AgentEventSubtype:
                    SessionEventProtoMapper.SerializeEvent((AgentEvent)(object)value!, writer);
                    return;
                case DispatchKind.SessionSnapshot:
                    SessionModelProtoMapper.SerializeSnapshot((SessionSnapshot)(object)value!, writer);
                    return;
                case DispatchKind.SessionSummary:
                    SessionModelProtoMapper.SerializeSummary((SessionSummary)(object)value!, writer);
                    return;
                case DispatchKind.SessionSummaryReadOnlyList:
                case DispatchKind.SessionSummaryList:
                    SessionModelProtoMapper.SerializeSummaryList((IReadOnlyList<SessionSummary>)(object)value!, writer);
                    return;
                case DispatchKind.SessionFilter:
                    SessionModelProtoMapper.SerializeFilter((SessionFilter)(object)value!, writer);
                    return;
                case DispatchKind.TurnResult:
                    SessionModelProtoMapper.SerializeTurnResult((TurnResult)(object)value!, writer);
                    return;
                case DispatchKind.TurnUsage:
                    SessionModelProtoMapper.SerializeTurnUsage((TurnUsage)(object)value!, writer);
                    return;
                case DispatchKind.PendingInteraction:
                    SessionModelProtoMapper.SerializePendingInteraction((PendingInteraction)(object)value!, writer);
                    return;
                case DispatchKind.InteractionResolution:
                    SessionModelProtoMapper.SerializeInteractionResolution((InteractionResolution)(object)value!, writer);
                    return;
                case DispatchKind.WorkerNodeInfo:
                    SessionModelProtoMapper.SerializeWorkerNodeInfo((WorkerNodeInfo)(object)value!, writer);
                    return;
                case DispatchKind.EffectWireEnvelope:
                    EffectProtoMapper.SerializeEnvelope((EffectWireEnvelope)(object)value!, writer);
                    return;
                case DispatchKind.EffectWireResult:
                    EffectProtoMapper.SerializeResult((EffectWireResult)(object)value!, writer);
                    return;
                case DispatchKind.Dynamic:
                    SerializeDynamicTo(value!, writer);
                    return;
                default:
                    throw new NotSupportedException(
                        $"ProtobufAgentSerializer does not support serializing type '{typeof(T).FullName}'.");
            }
        }

        public static T Deserialize(ReadOnlySpan<byte> payload)
        {
            switch (Kind)
            {
                case DispatchKind.AgentEvent:
                    return (T)(object)SessionEventProtoMapper.DeserializeEvent(payload);
                case DispatchKind.AgentEventSubtype:
                    AgentEvent evt = SessionEventProtoMapper.DeserializeEvent(payload);
                    if (evt is T typedEvent)
                    {
                        return typedEvent;
                    }

                    throw new InvalidDataException(
                        $"Deserialized AgentEvent runtime type '{evt.GetType().Name}' does not match requested type '{typeof(T).Name}'.");
                case DispatchKind.SessionSnapshot:
                    return (T)(object)SessionModelProtoMapper.DeserializeSnapshot(payload);
                case DispatchKind.SessionSummary:
                    return (T)(object)SessionModelProtoMapper.DeserializeSummary(payload);
                case DispatchKind.SessionSummaryReadOnlyList:
                case DispatchKind.SessionSummaryList:
                    return (T)(object)SessionModelProtoMapper.DeserializeSummaryList(payload);
                case DispatchKind.SessionFilter:
                    return (T)(object)SessionModelProtoMapper.DeserializeFilter(payload);
                case DispatchKind.TurnResult:
                    return (T)(object)SessionModelProtoMapper.DeserializeTurnResult(payload);
                case DispatchKind.TurnUsage:
                    return (T)(object)SessionModelProtoMapper.DeserializeTurnUsage(payload);
                case DispatchKind.PendingInteraction:
                    return (T)(object)SessionModelProtoMapper.DeserializePendingInteraction(payload);
                case DispatchKind.InteractionResolution:
                    return (T)(object)SessionModelProtoMapper.DeserializeInteractionResolution(payload);
                case DispatchKind.WorkerNodeInfo:
                    return (T)(object)SessionModelProtoMapper.DeserializeWorkerNodeInfo(payload);
                case DispatchKind.EffectWireEnvelope:
                    return (T)(object)EffectProtoMapper.DeserializeEnvelope(payload);
                case DispatchKind.EffectWireResult:
                    return (T)(object)EffectProtoMapper.DeserializeResult(payload);
                default:
                    throw new NotSupportedException(
                        $"ProtobufAgentSerializer does not support deserializing type '{typeof(T).FullName}'.");
            }
        }

        private static DispatchKind ResolveKind()
        {
            Type type = typeof(T);
            if (type == typeof(AgentEvent)) return DispatchKind.AgentEvent;
            if (typeof(AgentEvent).IsAssignableFrom(type)) return DispatchKind.AgentEventSubtype;
            if (type == typeof(SessionSnapshot)) return DispatchKind.SessionSnapshot;
            if (type == typeof(SessionSummary)) return DispatchKind.SessionSummary;
            if (type == typeof(IReadOnlyList<SessionSummary>)) return DispatchKind.SessionSummaryReadOnlyList;
            if (type == typeof(List<SessionSummary>)) return DispatchKind.SessionSummaryList;
            if (type == typeof(SessionFilter)) return DispatchKind.SessionFilter;
            if (type == typeof(TurnResult)) return DispatchKind.TurnResult;
            if (type == typeof(TurnUsage)) return DispatchKind.TurnUsage;
            if (type == typeof(PendingInteraction)) return DispatchKind.PendingInteraction;
            if (type == typeof(InteractionResolution)) return DispatchKind.InteractionResolution;
            if (type == typeof(WorkerNodeInfo)) return DispatchKind.WorkerNodeInfo;
            if (type == typeof(EffectWireEnvelope)) return DispatchKind.EffectWireEnvelope;
            if (type == typeof(EffectWireResult)) return DispatchKind.EffectWireResult;
            if (type == typeof(object) || type.IsInterface) return DispatchKind.Dynamic;
            return DispatchKind.Unsupported;
        }
    }

    private static ReadOnlyMemory<byte> SerializeDynamic(object value) => value switch
    {
        AgentEvent evt => SessionEventProtoMapper.SerializeEvent(evt),
        SessionSnapshot snapshot => SessionModelProtoMapper.SerializeSnapshot(snapshot),
        SessionSummary summary => SessionModelProtoMapper.SerializeSummary(summary),
        IReadOnlyList<SessionSummary> summaries => SessionModelProtoMapper.SerializeSummaryList(summaries),
        SessionFilter filter => SessionModelProtoMapper.SerializeFilter(filter),
        TurnResult turnResult => SessionModelProtoMapper.SerializeTurnResult(turnResult),
        TurnUsage turnUsage => SessionModelProtoMapper.SerializeTurnUsage(turnUsage),
        PendingInteraction interaction => SessionModelProtoMapper.SerializePendingInteraction(interaction),
        InteractionResolution resolution => SessionModelProtoMapper.SerializeInteractionResolution(resolution),
        WorkerNodeInfo workerNode => SessionModelProtoMapper.SerializeWorkerNodeInfo(workerNode),
        EffectWireEnvelope envelope => EffectProtoMapper.SerializeEnvelope(envelope),
        EffectWireResult result => EffectProtoMapper.SerializeResult(result),
        _ => throw new NotSupportedException(
            $"ProtobufAgentSerializer does not support serializing type '{value.GetType().FullName}'."),
    };

    private static void SerializeDynamicTo(object value, IBufferWriter<byte> writer)
    {
        switch (value)
        {
            case AgentEvent evt:
                SessionEventProtoMapper.SerializeEvent(evt, writer);
                return;
            case SessionSnapshot snapshot:
                SessionModelProtoMapper.SerializeSnapshot(snapshot, writer);
                return;
            case SessionSummary summary:
                SessionModelProtoMapper.SerializeSummary(summary, writer);
                return;
            case IReadOnlyList<SessionSummary> summaries:
                SessionModelProtoMapper.SerializeSummaryList(summaries, writer);
                return;
            case SessionFilter filter:
                SessionModelProtoMapper.SerializeFilter(filter, writer);
                return;
            case TurnResult turnResult:
                SessionModelProtoMapper.SerializeTurnResult(turnResult, writer);
                return;
            case TurnUsage turnUsage:
                SessionModelProtoMapper.SerializeTurnUsage(turnUsage, writer);
                return;
            case PendingInteraction interaction:
                SessionModelProtoMapper.SerializePendingInteraction(interaction, writer);
                return;
            case InteractionResolution resolution:
                SessionModelProtoMapper.SerializeInteractionResolution(resolution, writer);
                return;
            case WorkerNodeInfo workerNode:
                SessionModelProtoMapper.SerializeWorkerNodeInfo(workerNode, writer);
                return;
            case EffectWireEnvelope envelope:
                EffectProtoMapper.SerializeEnvelope(envelope, writer);
                return;
            case EffectWireResult result:
                EffectProtoMapper.SerializeResult(result, writer);
                return;
            default:
                throw new NotSupportedException(
                    $"ProtobufAgentSerializer does not support serializing type '{value.GetType().FullName}'.");
        }
    }
}
