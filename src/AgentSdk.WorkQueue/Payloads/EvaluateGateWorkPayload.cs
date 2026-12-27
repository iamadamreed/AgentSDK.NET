namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// Typed work-item payload for <c>fx.evaluate_gate</c> emitted by Behavior Tree transitions.
/// </summary>
/// <param name="RunId">Root run identifier owning the gate evaluation effect.</param>
/// <param name="Sequence">Monotonic run-input sequence number producing this effect.</param>
/// <param name="EffectIndex">Zero-based index of the effect within the transition batch.</param>
/// <param name="GateName">Logical stage-gate name to evaluate.</param>
/// <param name="NodeId">Behavior Tree node identifier originating the effect.</param>
public sealed record EvaluateGateWorkPayload(
    string RunId,
    ulong Sequence,
    int EffectIndex,
    string GateName,
    string NodeId);
