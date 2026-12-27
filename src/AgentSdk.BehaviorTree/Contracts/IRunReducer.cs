using System.Diagnostics.CodeAnalysis;

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Pure, deterministic, leaderless event-sourced reducer contract shared by dynamic
/// Behavior Tree interpreters and compile-time <c>[GeneratedBehaviorTree]</c> struct flows.
/// </summary>
/// <typeparam name="TState">Immutable runtime state type (heap record or zero-alloc struct).</typeparam>
/// <typeparam name="TInput">Event input type.</typeparam>
public interface IRunReducer<TState, TInput>
{
    /// <summary>Gets the stable flow identifier.</summary>
    string FlowId { get; }

    /// <summary>Gets the flow version string.</summary>
    string FlowVersion { get; }

    /// <summary>Gets the deterministic SHA-256 hex digest of the flow definition.</summary>
    string FlowHash { get; }

    /// <summary>
    /// Creates the initial runtime state and emits all intrinsic entry effects.
    /// </summary>
    /// <param name="initialBudgetUsd">Initial run budget in USD.</param>
    /// <param name="initialVariables">Optional initial string variables.</param>
    /// <returns>The initial state and ordered entry effects.</returns>
    (TState State, IReadOnlyList<BehaviorEffect> Effects) Start(
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null);

    /// <summary>
    /// Applies one input event to <paramref name="currentState"/> with zero I/O or wall-clock reads.
    /// </summary>
    /// <param name="currentState">Current immutable runtime state.</param>
    /// <param name="input">Input event to evaluate.</param>
    /// <returns>The step result containing next state, emitted effects, and trace metadata.</returns>
    [SuppressMessage(
        "Naming",
        "CA1716:Identifiers should not match keywords",
        Justification = "Matches the documented IRunReducer.Step contract.")]
    BehaviorStepResult<TState> Step(TState currentState, TInput input);

    /// <summary>Serializes a runtime state snapshot to canonical JSON.</summary>
    string SerializeState(TState state);

    /// <summary>Deserializes a runtime state snapshot from JSON.</summary>
    TState DeserializeState(string json);

    /// <summary>Serializes an input event to canonical JSON.</summary>
    string SerializeInput(TInput input);

    /// <summary>Deserializes an input event from JSON.</summary>
    TInput DeserializeInput(string json);
}
