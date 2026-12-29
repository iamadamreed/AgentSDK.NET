using System.Text.Json.Serialization;

namespace AgentSdk.BehaviorTree;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(BehaviorTreeDefinition))]
[JsonSerializable(typeof(BehaviorNode))]
[JsonSerializable(typeof(SelectNode))]
[JsonSerializable(typeof(FallbackNode))]
[JsonSerializable(typeof(SequenceNode))]
[JsonSerializable(typeof(ParallelNode))]
[JsonSerializable(typeof(AgentNode))]
[JsonSerializable(typeof(GateNode))]
[JsonSerializable(typeof(NodePlacementSpec))]
[JsonSerializable(typeof(AwaitNode))]
[JsonSerializable(typeof(RuleNode))]
[JsonSerializable(typeof(UseNode))]
[JsonSerializable(typeof(DirectiveNode))]
[JsonSerializable(typeof(BehaviorChild))]
[JsonSerializable(typeof(CuePattern))]
[JsonSerializable(typeof(NextTarget))]
[JsonSerializable(typeof(BehaviorCountSpec))]
[JsonSerializable(typeof(BehaviorLimits))]
[JsonSerializable(typeof(BehaviorState))]
[JsonSerializable(typeof(ActiveLeafCursor))]
[JsonSerializable(typeof(BehaviorInput))]
[JsonSerializable(typeof(BehaviorEffect))]
[JsonSerializable(typeof(SpawnAgentEffect))]
[JsonSerializable(typeof(CancelAgentEffect))]
[JsonSerializable(typeof(EvaluateGateEffect))]
[JsonSerializable(typeof(ParkForHumanEffect))]
[JsonSerializable(typeof(EscalateEffect))]
[JsonSerializable(typeof(CompleteRunEffect))]
[JsonSerializable(typeof(BehaviorStepResult<BehaviorState>))]
[JsonSerializable(typeof(ChoiceEvaluationResult))]
internal sealed partial class BehaviorTreeJsonContext : JsonSerializerContext;
