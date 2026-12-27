namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// Typed work-item payload for <c>fx.escalate</c> emitted by Behavior Tree transitions.
/// </summary>
/// <param name="RunId">Root run identifier being escalated.</param>
/// <param name="Sequence">Monotonic run-input sequence number producing this effect.</param>
/// <param name="EffectIndex">Zero-based index of the effect within the transition batch.</param>
/// <param name="Reason">Reason why the run is escalated.</param>
/// <param name="NodeId">Behavior Tree node identifier triggering escalation.</param>
public sealed record EscalateWorkPayload(
    string RunId,
    ulong Sequence,
    int EffectIndex,
    string Reason,
    string NodeId);
