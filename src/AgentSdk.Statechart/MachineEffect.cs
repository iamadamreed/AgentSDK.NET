using System.Text.Json.Serialization;

namespace AgentSdk.Statechart;

/// <summary>
/// Base polymorphic record for pure effect descriptors emitted by statechart transitions.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SpawnAgentEffect), "spawn_agent")]
[JsonDerivedType(typeof(EvaluateGateEffect), "evaluate_gate")]
[JsonDerivedType(typeof(ParkForHumanEffect), "park_for_human")]
[JsonDerivedType(typeof(EscalateEffect), "escalate")]
[JsonDerivedType(typeof(CompleteRunEffect), "complete_run")]
public abstract record MachineEffect;
