#if !NETSTANDARD2_0
using System.Text.Json.Serialization;
#endif

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Base polymorphic record for pure effect descriptors emitted by Behavior Tree transitions.
/// </summary>
#if !NETSTANDARD2_0
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SpawnAgentEffect), "spawn_agent")]
[JsonDerivedType(typeof(CancelAgentEffect), "cancel_agent")]
[JsonDerivedType(typeof(EvaluateGateEffect), "evaluate_gate")]
[JsonDerivedType(typeof(ParkForHumanEffect), "park_for_human")]
[JsonDerivedType(typeof(EscalateEffect), "escalate")]
[JsonDerivedType(typeof(CompleteRunEffect), "complete_run")]
#endif
public abstract record BehaviorEffect;
