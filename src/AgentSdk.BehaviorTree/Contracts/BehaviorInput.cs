namespace AgentSdk.BehaviorTree;

/// <summary>
/// Immutable input event (cue) fed into a Behavior Tree reducer tick.
/// </summary>
/// <param name="Cue">Event or cue identifier (for example <c>"work.ok"</c>, <c>"verify.pass"</c>, <c>"PARK"</c>, <c>"RESUME"</c>).</param>
/// <param name="TargetNodeId">Optional target leaf node id used to disambiguate concurrent parallel leaves listening to the same cue.</param>
/// <param name="PayloadJson">Optional JSON payload associated with the input event.</param>
/// <param name="By">Optional authenticated caller or owner identity.</param>
/// <param name="IsOwner">Indicates whether the caller is an authenticated owner.</param>
/// <param name="Confidence">Optional calibrated confidence score in <c>[0, 1]</c> for classifier/judge guards.</param>
/// <param name="CostSpentUsd">Optional USD cost deducted from <c>RemainingBudgetUsd</c> when this event is accepted.</param>
/// <param name="AtUtc">Optional virtual event timestamp; pure reducers never read the system clock.</param>
/// <param name="AddedArtifacts">Optional artifact names recorded into <c>PresentArtifacts</c> before guard evaluation.</param>
/// <param name="SetVariables">Optional key/value variables merged into <c>Variables</c> before guard evaluation.</param>
public sealed record BehaviorInput(
    string Cue,
    string? TargetNodeId = null,
    string? PayloadJson = null,
    string? By = null,
    bool IsOwner = false,
    double? Confidence = null,
    decimal? CostSpentUsd = null,
    DateTimeOffset? AtUtc = null,
    IReadOnlyList<string>? AddedArtifacts = null,
    IReadOnlyDictionary<string, string>? SetVariables = null);
