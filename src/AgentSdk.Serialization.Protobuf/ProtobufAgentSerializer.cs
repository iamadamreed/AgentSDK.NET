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

    /// <inheritdoc />
    public string ContentType => DefaultContentType;

    /// <inheritdoc />
    public string SchemaVersion => DefaultSchemaVersion;

    /// <inheritdoc />
    public ReadOnlyMemory<byte> Serialize<T>(T value)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        return value switch
        {
            AgentEvent evt => SessionProtoMapper.SerializeEvent(evt),
            SessionSnapshot snapshot => SessionProtoMapper.SerializeSnapshot(snapshot),
            SessionSummary summary => SessionProtoMapper.SerializeSummary(summary),
            IReadOnlyList<SessionSummary> summaries => SessionProtoMapper.SerializeSummaryList(summaries),
            SessionFilter filter => SessionProtoMapper.SerializeFilter(filter),
            TurnResult turnResult => SessionProtoMapper.SerializeTurnResult(turnResult),
            TurnUsage turnUsage => SessionProtoMapper.SerializeTurnUsage(turnUsage),
            PendingInteraction interaction => SessionProtoMapper.SerializePendingInteraction(interaction),
            InteractionResolution resolution => SessionProtoMapper.SerializeInteractionResolution(resolution),
            WorkerNodeInfo workerNode => SessionProtoMapper.SerializeWorkerNodeInfo(workerNode),
            EffectWireEnvelope envelope => EffectProtoMapper.SerializeEnvelope(envelope),
            EffectWireResult result => EffectProtoMapper.SerializeResult(result),
            _ => throw new NotSupportedException(
                $"ProtobufAgentSerializer does not support serializing type '{typeof(T).FullName}'."),
        };
    }

    /// <inheritdoc />
    public T Deserialize<T>(ReadOnlySpan<byte> payload)
    {
        Type targetType = typeof(T);

        if (IsAgentEventType(targetType))
        {
            AgentEvent evt = SessionProtoMapper.DeserializeEvent(payload);
            if (evt is T typedEvent)
            {
                return typedEvent;
            }

            throw new InvalidDataException(
                $"Deserialized AgentEvent runtime type '{evt.GetType().Name}' does not match requested type '{targetType.Name}'.");
        }

        object deserialized = DeserializeNonEvent(targetType, payload);
        return (T)deserialized;
    }

    private static bool IsAgentEventType(Type type) =>
        type == typeof(AgentEvent)
        || type == typeof(AgentProcessEvent)
        || type == typeof(ContentDeltaEvent)
        || type == typeof(FlowControlEvent)
        || type == typeof(InteractionRequestedEvent)
        || type == typeof(InteractionResolvedEvent)
        || type == typeof(NoticeEvent)
        || type == typeof(QuotaObservedEvent)
        || type == typeof(SendAdmittedEvent)
        || type == typeof(SessionStateChangedEvent)
        || type == typeof(TranscriptItemEvent)
        || type == typeof(TurnEvent)
        || type == typeof(UsageObservedEvent)
        || type == typeof(UnknownAgentEvent);

    private static object DeserializeNonEvent(Type targetType, ReadOnlySpan<byte> payload)
    {
        object? sessionObject = TryDeserializeSessionObject(targetType, payload);
        if (sessionObject is not null)
        {
            return sessionObject;
        }

        if (targetType == typeof(EffectWireEnvelope))
        {
            return EffectProtoMapper.DeserializeEnvelope(payload);
        }

        if (targetType == typeof(EffectWireResult))
        {
            return EffectProtoMapper.DeserializeResult(payload);
        }

        throw new NotSupportedException(
            $"ProtobufAgentSerializer does not support deserializing type '{targetType.FullName}'.");
    }

    private static object? TryDeserializeSessionObject(Type targetType, ReadOnlySpan<byte> payload)
    {
        if (targetType == typeof(SessionSnapshot))
        {
            return SessionProtoMapper.DeserializeSnapshot(payload);
        }

        if (targetType == typeof(SessionSummary))
        {
            return SessionProtoMapper.DeserializeSummary(payload);
        }

        if (targetType == typeof(IReadOnlyList<SessionSummary>))
        {
            return SessionProtoMapper.DeserializeSummaryList(payload);
        }

        if (targetType == typeof(List<SessionSummary>))
        {
            IReadOnlyList<SessionSummary> summaries = SessionProtoMapper.DeserializeSummaryList(payload);
            return summaries as List<SessionSummary> ?? [.. summaries];
        }

        if (targetType == typeof(SessionFilter))
        {
            return SessionProtoMapper.DeserializeFilter(payload);
        }

        if (targetType == typeof(TurnResult))
        {
            return SessionProtoMapper.DeserializeTurnResult(payload);
        }

        if (targetType == typeof(TurnUsage))
        {
            return SessionProtoMapper.DeserializeTurnUsage(payload);
        }

        if (targetType == typeof(PendingInteraction))
        {
            return SessionProtoMapper.DeserializePendingInteraction(payload);
        }

        if (targetType == typeof(InteractionResolution))
        {
            return SessionProtoMapper.DeserializeInteractionResolution(payload);
        }

        if (targetType == typeof(WorkerNodeInfo))
        {
            return SessionProtoMapper.DeserializeWorkerNodeInfo(payload);
        }

        return null;
    }
}
