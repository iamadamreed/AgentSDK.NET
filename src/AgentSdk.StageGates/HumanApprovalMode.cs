namespace AgentSdk.StageGates;

/// <summary>
/// Configures how <see cref="HumanApprovalStageGate"/> handles human sign-off.
/// </summary>
public enum HumanApprovalMode
{
    /// <summary>Always pauses execution and awaits explicit human approval.</summary>
    AlwaysAsk = 1,

    /// <summary>Auto-approves routine low-risk diffs and pauses only when a configured risk trigger fires.</summary>
    AskOnRiskTrigger = 2,

    /// <summary>Holds irreversible actions for the configured undo window before proceeding.</summary>
    UndoWindow = 3,

    /// <summary>Automatically approves without pausing for human sign-off.</summary>
    AutoApprove = 4,
}
