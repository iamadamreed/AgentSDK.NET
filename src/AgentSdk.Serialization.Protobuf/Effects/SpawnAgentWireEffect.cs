namespace AgentSdk.Serialization.Protobuf.Effects;

/// <summary>
/// Wire payload requesting a worker to spawn an agent run.
/// </summary>
/// <param name="AgentSlug">The canonical agent slug to invoke.</param>
/// <param name="StateId">The workflow state identifier associated with the spawn.</param>
/// <param name="PromptTemplate">Optional prompt template override.</param>
public sealed record SpawnAgentWireEffect(string AgentSlug, string StateId, string? PromptTemplate = null);
