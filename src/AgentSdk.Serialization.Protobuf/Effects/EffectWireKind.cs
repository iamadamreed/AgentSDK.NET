namespace AgentSdk.Serialization.Protobuf.Effects;

/// <summary>
/// Discriminates the payload variant carried by an <see cref="EffectWireEnvelope"/>.
/// </summary>
public enum EffectWireKind
{
    /// <summary>No effect payload variant was specified.</summary>
    Unspecified = 0,

    /// <summary>Spawn an agent run for a workflow state.</summary>
    SpawnAgent = 1,

    /// <summary>Evaluate a named stage gate.</summary>
    EvaluateGate = 2,

    /// <summary>Park execution pending human input.</summary>
    ParkForHuman = 3,

    /// <summary>Escalate execution for operator intervention.</summary>
    Escalate = 4,

    /// <summary>Complete the enclosing workflow run.</summary>
    CompleteRun = 5,

    /// <summary>Dispatch custom typed work payload.</summary>
    CustomWork = 6,
}
