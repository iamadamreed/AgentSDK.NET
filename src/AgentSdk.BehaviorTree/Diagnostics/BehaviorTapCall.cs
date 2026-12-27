namespace AgentSdk.BehaviorTree;

/// <summary>
/// Captured invocation and result snapshot recorded by <see cref="BehaviorTreeTap"/>.
/// </summary>
/// <param name="Definition">Behavior Tree definition evaluated during the tick.</param>
/// <param name="InputState">Immutable state prior to the tick.</param>
/// <param name="Input">Input event evaluated during the tick.</param>
/// <param name="Result">Result produced by the engine (or substitute).</param>
/// <param name="Duration">Elapsed monotonic tick duration.</param>
/// <param name="BudgetExceeded">True when the tick exceeded its step budget.</param>
public sealed record BehaviorTapCall(
    BehaviorTreeDefinition Definition,
    BehaviorState InputState,
    BehaviorInput Input,
    BehaviorStepResult<BehaviorState>? Result = null,
    TimeSpan Duration = default,
    bool BudgetExceeded = false);
