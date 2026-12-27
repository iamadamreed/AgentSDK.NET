namespace AgentSdk.BehaviorTree;

/// <summary>
/// Result returned by a single pure Behavior Tree reducer tick.
/// </summary>
/// <typeparam name="TState">Immutable runtime state type.</typeparam>
/// <param name="NextState">Resulting runtime state (unchanged when rejected).</param>
/// <param name="Effects">Ordered pure effect descriptors emitted during the tick.</param>
/// <param name="FiredAddresses">Canonical rule/node addresses evaluated and taken during the tick.</param>
/// <param name="StepsSpent">Number of metered evaluation steps consumed during the tick.</param>
/// <param name="WasRejected">True when the input was ignored or rejected by guards.</param>
/// <param name="RejectionReason">Human-readable rejection reason when <paramref name="WasRejected"/> is true.</param>
public readonly record struct BehaviorStepResult<TState>(
    TState NextState,
    IReadOnlyList<BehaviorEffect> Effects,
    IReadOnlyList<string> FiredAddresses,
    int StepsSpent,
    bool WasRejected = false,
    string? RejectionReason = null);
