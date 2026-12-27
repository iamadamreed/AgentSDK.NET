namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// Typed work-item payload for <c>fx.park_for_human</c> emitted by Behavior Tree transitions.
/// </summary>
/// <param name="RunId">Root run identifier being parked.</param>
/// <param name="Sequence">Monotonic run-input sequence number producing this effect.</param>
/// <param name="EffectIndex">Zero-based index of the effect within the transition batch.</param>
/// <param name="Reason">Reason why human intervention is required.</param>
/// <param name="ParkedSummary">Summary presented to the operator while the run is parked.</param>
public sealed record ParkForHumanWorkPayload(
    string RunId,
    ulong Sequence,
    int EffectIndex,
    string Reason,
    string ParkedSummary);
