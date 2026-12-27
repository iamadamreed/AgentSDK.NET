using System.Diagnostics.CodeAnalysis;

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Pure deterministic engine compiling and executing <see cref="BehaviorTreeDefinition"/> genomes.
/// </summary>
public interface IBehaviorTreeEngine
{
    /// <summary>Compiles and caches <paramref name="definition"/> into an executable <see cref="IBehaviorFlow"/>.</summary>
    IBehaviorFlow Compile(BehaviorTreeDefinition definition);

    /// <summary>Creates the initial state for <paramref name="definition"/> and emits intrinsic entry effects.</summary>
    (BehaviorState State, IReadOnlyList<BehaviorEffect> Effects) Start(
        BehaviorTreeDefinition definition,
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null);

    /// <summary>Applies <paramref name="input"/> to <paramref name="currentState"/> with zero I/O.</summary>
    [SuppressMessage(
        "Naming",
        "CA1716:Identifiers should not match keywords",
        Justification = "Matches the documented IBehaviorTreeEngine.Step contract.")]
    BehaviorStepResult<BehaviorState> Step(
        BehaviorTreeDefinition definition,
        BehaviorState currentState,
        BehaviorInput input);

    /// <summary>Evaluates a candidate cue choice synchronously against <paramref name="definition"/>.</summary>
    ChoiceEvaluationResult EvaluateChoice(
        BehaviorTreeDefinition definition,
        BehaviorState currentState,
        BehaviorInput input);

    /// <summary>Returns the sorted list of cues currently enabled from <paramref name="currentState"/>.</summary>
    IReadOnlyList<string> GetLegalCues(
        BehaviorTreeDefinition definition,
        BehaviorState currentState);
}
