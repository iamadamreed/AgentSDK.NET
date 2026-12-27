namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// Typed work-item payload for <c>fx.complete_run</c> emitted by Behavior Tree transitions.
/// </summary>
/// <param name="RunId">Root run identifier being completed.</param>
/// <param name="Sequence">Monotonic run-input sequence number producing this effect.</param>
/// <param name="EffectIndex">Zero-based index of the effect within the transition batch.</param>
/// <param name="Outcome">Terminal outcome label for the run.</param>
/// <param name="NodeId">Behavior Tree node identifier completing the run.</param>
public sealed record CompleteRunWorkPayload(
    string RunId,
    ulong Sequence,
    int EffectIndex,
    string Outcome,
    string NodeId);
