namespace AgentSdk.Statechart;

/// <summary>
/// Result returned by a pure statechart reducer step.
/// </summary>
/// <param name="NextState">The resulting machine state (equal to the input state when rejected).</param>
/// <param name="Effects">The ordered list of effects emitted by accepted transitions.</param>
/// <param name="WasRejected">True if the input could not be applied.</param>
/// <param name="RejectionReason">The human-readable rejection reason when <paramref name="WasRejected"/> is true.</param>
public sealed record MachineTransitionResult(
    MachineState NextState,
    IReadOnlyList<MachineEffect> Effects,
    bool WasRejected = false,
    string? RejectionReason = null);
