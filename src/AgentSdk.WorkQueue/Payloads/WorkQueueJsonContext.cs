using System.Text.Json.Serialization;

namespace AgentSdk.WorkQueue.Payloads;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SpawnAgentWorkPayload))]
[JsonSerializable(typeof(CancelAgentWorkPayload))]
[JsonSerializable(typeof(EvaluateGateWorkPayload))]
[JsonSerializable(typeof(ParkForHumanWorkPayload))]
[JsonSerializable(typeof(EscalateWorkPayload))]
[JsonSerializable(typeof(CompleteRunWorkPayload))]
[JsonSerializable(typeof(SubagentSpawnWorkPayload))]
[JsonSerializable(typeof(SubagentForkWorkPayload))]
[JsonSerializable(typeof(SubagentBarrierWakeWorkPayload))]
[JsonSerializable(typeof(WakeInboxWorkPayload))]
[JsonSerializable(typeof(ResolveInteractionWorkPayload))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
internal sealed partial class WorkQueueJsonContext : JsonSerializerContext;
