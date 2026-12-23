namespace AgentSdk.Statechart;

/// <summary>
/// Effect instructing the host runtime to spawn or resume an agent for a state.
/// </summary>
/// <param name="AgentSlug">The canonical agent package slug to execute.</param>
/// <param name="StateId">The target state identifier associated with the agent work.</param>
/// <param name="PromptTemplate">An optional prompt template key or inline template.</param>
public sealed record SpawnAgentEffect(
    string AgentSlug,
    string StateId,
    string? PromptTemplate = null) : MachineEffect;
