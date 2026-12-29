namespace AgentSdk.BehaviorTree;

/// <summary>
/// Leaf node evaluating a deterministic stage gate outside the LLM.
/// </summary>
public sealed record GateNode : BehaviorNode
{
    /// <summary>Gets the stage gate name to evaluate.</summary>
    public required string GateName { get; init; }

    /// <summary>Gets optional stage gate names required before entering this gate.</summary>
    public IReadOnlyList<string>? RequiresGates { get; init; }

    /// <summary>Gets the cue resolving this gate as passed.</summary>
    public string PassCue { get; init; } = "verify.pass";

    /// <summary>Gets the cue resolving this gate as failed.</summary>
    public string FailCue { get; init; } = "verify.fail";

    /// <summary>Gets a value indicating whether passing marks <see cref="GateName"/> in <c>PassedGates</c>.</summary>
    public bool MarkGateOnPass { get; init; } = true;

    /// <summary>Gets a value indicating whether failing clears previously passed verification gates.</summary>
    public bool ClearGatesOnFail { get; init; }

    /// <summary>Gets an optional counter name spent on failure.</summary>
    public string? SpendOnFail { get; init; }

    /// <summary>Gets an optional target executed on failure.</summary>
    public NextTarget? OnFail { get; init; }

    /// <summary>Gets optional distributed placement constraints propagated on <see cref="EvaluateGateEffect"/>.</summary>
    public NodePlacementSpec? Placement { get; init; }
}
