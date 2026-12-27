using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// AOT-safe serializer helpers for typed work-item payload contracts backed by <c>WorkQueueJsonContext</c>.
/// </summary>
public static class WorkItemPayloadSerializer
{
    /// <summary>Serializes a <see cref="SpawnAgentWorkPayload"/> to camelCase JSON.</summary>
    public static string Serialize(SpawnAgentWorkPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, WorkQueueJsonContext.Default.SpawnAgentWorkPayload);
    }

    /// <summary>Serializes a <see cref="CancelAgentWorkPayload"/> to camelCase JSON.</summary>
    public static string Serialize(CancelAgentWorkPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, WorkQueueJsonContext.Default.CancelAgentWorkPayload);
    }

    /// <summary>Serializes an <see cref="EvaluateGateWorkPayload"/> to camelCase JSON.</summary>
    public static string Serialize(EvaluateGateWorkPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, WorkQueueJsonContext.Default.EvaluateGateWorkPayload);
    }

    /// <summary>Serializes a <see cref="ParkForHumanWorkPayload"/> to camelCase JSON.</summary>
    public static string Serialize(ParkForHumanWorkPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, WorkQueueJsonContext.Default.ParkForHumanWorkPayload);
    }

    /// <summary>Serializes an <see cref="EscalateWorkPayload"/> to camelCase JSON.</summary>
    public static string Serialize(EscalateWorkPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, WorkQueueJsonContext.Default.EscalateWorkPayload);
    }

    /// <summary>Serializes a <see cref="CompleteRunWorkPayload"/> to camelCase JSON.</summary>
    public static string Serialize(CompleteRunWorkPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, WorkQueueJsonContext.Default.CompleteRunWorkPayload);
    }

    /// <summary>Serializes a <see cref="SubagentSpawnWorkPayload"/> to camelCase JSON.</summary>
    public static string Serialize(SubagentSpawnWorkPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, WorkQueueJsonContext.Default.SubagentSpawnWorkPayload);
    }

    /// <summary>Serializes a <see cref="SubagentForkWorkPayload"/> to camelCase JSON.</summary>
    public static string Serialize(SubagentForkWorkPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, WorkQueueJsonContext.Default.SubagentForkWorkPayload);
    }

    /// <summary>Serializes a <see cref="SubagentBarrierWakeWorkPayload"/> to camelCase JSON.</summary>
    public static string Serialize(SubagentBarrierWakeWorkPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, WorkQueueJsonContext.Default.SubagentBarrierWakeWorkPayload);
    }

    /// <summary>Serializes a <see cref="WakeInboxWorkPayload"/> to camelCase JSON.</summary>
    public static string Serialize(WakeInboxWorkPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, WorkQueueJsonContext.Default.WakeInboxWorkPayload);
    }

    /// <summary>Serializes a <see cref="ResolveInteractionWorkPayload"/> to camelCase JSON.</summary>
    public static string Serialize(ResolveInteractionWorkPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return JsonSerializer.Serialize(payload, WorkQueueJsonContext.Default.ResolveInteractionWorkPayload);
    }

    /// <summary>Deserializes a <see cref="SpawnAgentWorkPayload"/> from JSON.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static SpawnAgentWorkPayload DeserializeSpawnAgent(string json) =>
        DeserializeRequired(json, WorkQueueJsonContext.Default.SpawnAgentWorkPayload);

    /// <summary>Deserializes a <see cref="SpawnAgentWorkPayload"/> from UTF-8 JSON bytes.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static SpawnAgentWorkPayload DeserializeSpawnAgent(ReadOnlySpan<byte> utf8Json) =>
        DeserializeRequired(utf8Json, WorkQueueJsonContext.Default.SpawnAgentWorkPayload);

    /// <summary>Deserializes a <see cref="CancelAgentWorkPayload"/> from JSON.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static CancelAgentWorkPayload DeserializeCancelAgent(string json) =>
        DeserializeRequired(json, WorkQueueJsonContext.Default.CancelAgentWorkPayload);

    /// <summary>Deserializes a <see cref="CancelAgentWorkPayload"/> from UTF-8 JSON bytes.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static CancelAgentWorkPayload DeserializeCancelAgent(ReadOnlySpan<byte> utf8Json) =>
        DeserializeRequired(utf8Json, WorkQueueJsonContext.Default.CancelAgentWorkPayload);

    /// <summary>Deserializes an <see cref="EvaluateGateWorkPayload"/> from JSON.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static EvaluateGateWorkPayload DeserializeEvaluateGate(string json) =>
        DeserializeRequired(json, WorkQueueJsonContext.Default.EvaluateGateWorkPayload);

    /// <summary>Deserializes an <see cref="EvaluateGateWorkPayload"/> from UTF-8 JSON bytes.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static EvaluateGateWorkPayload DeserializeEvaluateGate(ReadOnlySpan<byte> utf8Json) =>
        DeserializeRequired(utf8Json, WorkQueueJsonContext.Default.EvaluateGateWorkPayload);

    /// <summary>Deserializes a <see cref="ParkForHumanWorkPayload"/> from JSON.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static ParkForHumanWorkPayload DeserializeParkForHuman(string json) =>
        DeserializeRequired(json, WorkQueueJsonContext.Default.ParkForHumanWorkPayload);

    /// <summary>Deserializes a <see cref="ParkForHumanWorkPayload"/> from UTF-8 JSON bytes.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static ParkForHumanWorkPayload DeserializeParkForHuman(ReadOnlySpan<byte> utf8Json) =>
        DeserializeRequired(utf8Json, WorkQueueJsonContext.Default.ParkForHumanWorkPayload);

    /// <summary>Deserializes an <see cref="EscalateWorkPayload"/> from JSON.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static EscalateWorkPayload DeserializeEscalate(string json) =>
        DeserializeRequired(json, WorkQueueJsonContext.Default.EscalateWorkPayload);

    /// <summary>Deserializes an <see cref="EscalateWorkPayload"/> from UTF-8 JSON bytes.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static EscalateWorkPayload DeserializeEscalate(ReadOnlySpan<byte> utf8Json) =>
        DeserializeRequired(utf8Json, WorkQueueJsonContext.Default.EscalateWorkPayload);

    /// <summary>Deserializes a <see cref="CompleteRunWorkPayload"/> from JSON.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static CompleteRunWorkPayload DeserializeCompleteRun(string json) =>
        DeserializeRequired(json, WorkQueueJsonContext.Default.CompleteRunWorkPayload);

    /// <summary>Deserializes a <see cref="CompleteRunWorkPayload"/> from UTF-8 JSON bytes.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static CompleteRunWorkPayload DeserializeCompleteRun(ReadOnlySpan<byte> utf8Json) =>
        DeserializeRequired(utf8Json, WorkQueueJsonContext.Default.CompleteRunWorkPayload);

    /// <summary>Deserializes a <see cref="SubagentSpawnWorkPayload"/> from JSON.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static SubagentSpawnWorkPayload DeserializeSubagentSpawn(string json) =>
        DeserializeRequired(json, WorkQueueJsonContext.Default.SubagentSpawnWorkPayload);

    /// <summary>Deserializes a <see cref="SubagentSpawnWorkPayload"/> from UTF-8 JSON bytes.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static SubagentSpawnWorkPayload DeserializeSubagentSpawn(ReadOnlySpan<byte> utf8Json) =>
        DeserializeRequired(utf8Json, WorkQueueJsonContext.Default.SubagentSpawnWorkPayload);

    /// <summary>Deserializes a <see cref="SubagentForkWorkPayload"/> from JSON.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static SubagentForkWorkPayload DeserializeSubagentFork(string json) =>
        DeserializeRequired(json, WorkQueueJsonContext.Default.SubagentForkWorkPayload);

    /// <summary>Deserializes a <see cref="SubagentForkWorkPayload"/> from UTF-8 JSON bytes.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static SubagentForkWorkPayload DeserializeSubagentFork(ReadOnlySpan<byte> utf8Json) =>
        DeserializeRequired(utf8Json, WorkQueueJsonContext.Default.SubagentForkWorkPayload);

    /// <summary>Deserializes a <see cref="SubagentBarrierWakeWorkPayload"/> from JSON.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static SubagentBarrierWakeWorkPayload DeserializeSubagentBarrierWake(string json) =>
        DeserializeRequired(json, WorkQueueJsonContext.Default.SubagentBarrierWakeWorkPayload);

    /// <summary>Deserializes a <see cref="SubagentBarrierWakeWorkPayload"/> from UTF-8 JSON bytes.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static SubagentBarrierWakeWorkPayload DeserializeSubagentBarrierWake(ReadOnlySpan<byte> utf8Json) =>
        DeserializeRequired(utf8Json, WorkQueueJsonContext.Default.SubagentBarrierWakeWorkPayload);

    /// <summary>Deserializes a <see cref="WakeInboxWorkPayload"/> from JSON.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static WakeInboxWorkPayload DeserializeWakeInbox(string json) =>
        DeserializeRequired(json, WorkQueueJsonContext.Default.WakeInboxWorkPayload);

    /// <summary>Deserializes a <see cref="WakeInboxWorkPayload"/> from UTF-8 JSON bytes.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static WakeInboxWorkPayload DeserializeWakeInbox(ReadOnlySpan<byte> utf8Json) =>
        DeserializeRequired(utf8Json, WorkQueueJsonContext.Default.WakeInboxWorkPayload);

    /// <summary>Deserializes a <see cref="ResolveInteractionWorkPayload"/> from JSON.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static ResolveInteractionWorkPayload DeserializeResolveInteraction(string json) =>
        DeserializeRequired(json, WorkQueueJsonContext.Default.ResolveInteractionWorkPayload);

    /// <summary>Deserializes a <see cref="ResolveInteractionWorkPayload"/> from UTF-8 JSON bytes.</summary>
    /// <exception cref="JsonException">Thrown when JSON is invalid or deserializes to <see langword="null"/>.</exception>
    public static ResolveInteractionWorkPayload DeserializeResolveInteraction(ReadOnlySpan<byte> utf8Json) =>
        DeserializeRequired(utf8Json, WorkQueueJsonContext.Default.ResolveInteractionWorkPayload);

    private static T DeserializeRequired<T>(string json, JsonTypeInfo<T> typeInfo)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(json);
        return JsonSerializer.Deserialize(json, typeInfo)
            ?? throw new JsonException($"Deserialized '{typeof(T).Name}' payload was null.");
    }

    private static T DeserializeRequired<T>(ReadOnlySpan<byte> utf8Json, JsonTypeInfo<T> typeInfo)
        where T : class =>
        JsonSerializer.Deserialize(utf8Json, typeInfo)
            ?? throw new JsonException($"Deserialized '{typeof(T).Name}' payload was null.");
}
