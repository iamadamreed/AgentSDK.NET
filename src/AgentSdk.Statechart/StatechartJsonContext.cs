using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Serialization;

namespace AgentSdk.Statechart;

/// <summary>
/// AOT-safe source-generated JSON serialization context for statechart IR and runtime types.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    Converters = [typeof(ReadOnlySetStringJsonConverter)])]
[JsonSerializable(typeof(MachineDefinition))]
[JsonSerializable(typeof(StateNode))]
[JsonSerializable(typeof(TransitionDefinition))]
[JsonSerializable(typeof(TransitionGuardSpec))]
[JsonSerializable(typeof(MachineContext))]
[JsonSerializable(typeof(MachineState))]
[JsonSerializable(typeof(MachineInput))]
[JsonSerializable(typeof(MachineEffect))]
[JsonSerializable(typeof(SpawnAgentEffect))]
[JsonSerializable(typeof(EvaluateGateEffect))]
[JsonSerializable(typeof(ParkForHumanEffect))]
[JsonSerializable(typeof(EscalateEffect))]
[JsonSerializable(typeof(CompleteRunEffect))]
[JsonSerializable(typeof(ChoiceEvaluationResult))]
[JsonSerializable(typeof(MachineTransitionResult))]
[JsonSerializable(typeof(PathCheckViolation))]
[JsonSerializable(typeof(PathCheckReport))]
internal sealed partial class StatechartJsonContext : JsonSerializerContext;
