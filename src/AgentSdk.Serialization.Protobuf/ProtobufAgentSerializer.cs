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

        return value switch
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
                $"ProtobufAgentSerializer does not support serializing type '{typeof(T).FullName}'."),
        };
    }

    /// <inheritdoc cref="IAgentSerializer.Serialize{T}(T, IBufferWriter{byte})" />
    public void Serialize<T>(T value, IBufferWriter<byte> writer)
    {
        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        ArgumentNullException.ThrowIfNull(writer);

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
                    $"ProtobufAgentSerializer does not support serializing type '{typeof(T).FullName}'.");
        }
    }

    /// <inheritdoc cref="IAgentSerializer.Deserialize{T}(ReadOnlySpan{byte})" />
    public T Deserialize<T>(ReadOnlySpan<byte> payload)
    {
        Type targetType = typeof(T);

        // Hot-path exact checks first.
        if (targetType == typeof(AgentEvent))
        {
            return (T)(object)SessionEventProtoMapper.DeserializeEvent(payload);
        }

        if (targetType == typeof(SessionSnapshot))
        {
            return (T)(object)SessionModelProtoMapper.DeserializeSnapshot(payload);
        }

        if (targetType == typeof(ContentDeltaEvent) || typeof(AgentEvent).IsAssignableFrom(targetType))
        {
            AgentEvent evt = SessionEventProtoMapper.DeserializeEvent(payload);
            if (evt is T typedEvent)
            {
                return typedEvent;
            }

            throw new InvalidDataException(
                $"Deserialized AgentEvent runtime type '{evt.GetType().Name}' does not match requested type '{targetType.Name}'.");
        }

        return (T)DeserializeNonEvent(targetType, payload);
    }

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
        if (targetType == typeof(SessionSummary))
        {
            return SessionModelProtoMapper.DeserializeSummary(payload);
        }

        if (targetType == typeof(IReadOnlyList<SessionSummary>))
        {
            return SessionModelProtoMapper.DeserializeSummaryList(payload);
        }

        if (targetType == typeof(List<SessionSummary>))
        {
            IReadOnlyList<SessionSummary> summaries = SessionModelProtoMapper.DeserializeSummaryList(payload);
            return summaries as List<SessionSummary> ?? [.. summaries];
        }

        if (targetType == typeof(SessionFilter))
        {
            return SessionModelProtoMapper.DeserializeFilter(payload);
        }

        if (targetType == typeof(TurnResult))
        {
            return SessionModelProtoMapper.DeserializeTurnResult(payload);
        }

        if (targetType == typeof(TurnUsage))
        {
            return SessionModelProtoMapper.DeserializeTurnUsage(payload);
        }

        if (targetType == typeof(PendingInteraction))
        {
            return SessionModelProtoMapper.DeserializePendingInteraction(payload);
        }

        if (targetType == typeof(InteractionResolution))
        {
            return SessionModelProtoMapper.DeserializeInteractionResolution(payload);
        }

        if (targetType == typeof(WorkerNodeInfo))
        {
            return SessionModelProtoMapper.DeserializeWorkerNodeInfo(payload);
        }

        return null;
    }
}
