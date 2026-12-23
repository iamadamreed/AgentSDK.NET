namespace AgentSdk.Statechart;

/// <summary>
/// Pure deterministic statechart reducer supporting hierarchical, parallel, and history semantics.
/// </summary>
public interface IStatechartEngine
{
    /// <summary>
    /// Creates the initial runtime state by entering <see cref="MachineDefinition.InitialStateId"/>.
    /// </summary>
    /// <param name="definition">The statechart definition.</param>
    /// <param name="initialBudgetUsd">The initial budget in USD.</param>
    /// <param name="initialVariables">Optional initial string context variables.</param>
    /// <returns>The initialized runtime state.</returns>
    MachineState CreateInitialState(
        MachineDefinition definition,
        decimal initialBudgetUsd = 0m,
        IReadOnlyDictionary<string, string>? initialVariables = null);

    /// <summary>
    /// Applies an input event to the current machine state without performing I/O.
    /// </summary>
    /// <param name="definition">The statechart definition.</param>
    /// <param name="currentState">The current runtime state.</param>
    /// <param name="input">The event input to evaluate.</param>
    /// <returns>The transition result containing the next state, emitted effects, or rejection reason.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Naming",
        "CA1716:Identifiers should not match keywords",
        Justification = "Matches the documented IStatechartEngine.Step contract.")]
    MachineTransitionResult Step(
        MachineDefinition definition,
        MachineState currentState,
        MachineInput input);

    /// <summary>
    /// Evaluates whether a proposed event choice is accepted from the current state and reports legal events.
    /// </summary>
    /// <param name="definition">The statechart definition.</param>
    /// <param name="currentState">The current runtime state.</param>
    /// <param name="input">The candidate event input to evaluate.</param>
    /// <returns>The choice evaluation result.</returns>
    ChoiceEvaluationResult EvaluateChoice(
        MachineDefinition definition,
        MachineState currentState,
        MachineInput input);

    /// <summary>
    /// Returns the sorted list of events currently enabled from the given machine state.
    /// </summary>
    /// <param name="definition">The statechart definition.</param>
    /// <param name="currentState">The current runtime state.</param>
    /// <returns>The ordered list of legal event names.</returns>
    IReadOnlyList<string> GetLegalEvents(
        MachineDefinition definition,
        MachineState currentState);
}
