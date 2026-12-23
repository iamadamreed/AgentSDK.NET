namespace AgentSdk.StageGates;

/// <summary>
/// Represents the deterministic outcome of evaluating a stage gate.
/// </summary>
public enum GateStatus
{
    /// <summary>The gate passed all checks.</summary>
    Passed = 1,

    /// <summary>The gate failed with actionable findings the builder can retry to fix.</summary>
    FailedRetryable = 2,

    /// <summary>The gate failed with a terminal policy or invariant violation that must not retry automatically.</summary>
    FailedTerminal = 3,

    /// <summary>The gate is paused awaiting human approval or an undo window.</summary>
    AwaitingHuman = 4,
}
