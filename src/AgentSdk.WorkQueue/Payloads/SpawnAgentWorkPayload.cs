namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// Typed work-item payload for <c>fx.spawn_agent</c> emitted by Behavior Tree transitions.
/// </summary>
/// <param name="RunId">Root run identifier owning the spawned effect.</param>
/// <param name="Sequence">Monotonic run-input sequence number producing this effect.</param>
/// <param name="EffectIndex">Zero-based index of the effect within the transition batch.</param>
/// <param name="AgentSlug">Target agent package slug to execute.</param>
/// <param name="NodeId">Behavior Tree node identifier originating the effect.</param>
/// <param name="PromptTemplate">Optional prompt template passed to the spawned agent.</param>
/// <param name="SessionMode">Session execution mode (defaults to <c>"spawn"</c>).</param>
public sealed record SpawnAgentWorkPayload(
    string RunId,
    ulong Sequence,
    int EffectIndex,
    string AgentSlug,
    string NodeId,
    string? PromptTemplate = null,
    string SessionMode = "spawn");
