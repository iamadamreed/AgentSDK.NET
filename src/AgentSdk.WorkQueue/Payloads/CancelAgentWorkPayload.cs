namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// Typed work-item payload for <c>fx.cancel_agent</c> emitted by Behavior Tree transitions.
/// </summary>
/// <param name="RunId">Root run identifier owning the cancelled effect.</param>
/// <param name="Sequence">Monotonic run-input sequence number producing this effect.</param>
/// <param name="EffectIndex">Zero-based index of the effect within the transition batch.</param>
/// <param name="NodeId">Behavior Tree node identifier to cancel.</param>
/// <param name="Reason">Human-readable cancellation reason.</param>
/// <param name="SessionId">Optional session identifier associated with the cancelled agent.</param>
/// <param name="OwnerWorkerId">Optional worker identifier owning the session or effect being cancelled.</param>
public sealed record CancelAgentWorkPayload(
    string RunId,
    ulong Sequence,
    int EffectIndex,
    string NodeId,
    string Reason,
    string? SessionId = null,
    string? OwnerWorkerId = null);
