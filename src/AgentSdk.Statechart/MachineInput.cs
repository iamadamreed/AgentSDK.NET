namespace AgentSdk.Statechart;

/// <summary>
/// Event input submitted to a statechart engine transition step.
/// </summary>
/// <param name="EventName">The name of the event being raised.</param>
/// <param name="PayloadJson">Optional JSON payload associated with the event.</param>
/// <param name="AddedArtifacts">Optional artifact names added when the event is accepted.</param>
/// <param name="PassedGateName">Optional stage gate name marked passed when the event is accepted.</param>
/// <param name="CostSpentUsd">Optional USD cost incurred by this event when accepted.</param>
/// <param name="By">Optional actor identifier or role raising the event for <c>byOwner</c>/role guards.</param>
public sealed record MachineInput(
    string EventName,
    string? PayloadJson = null,
    IReadOnlyList<string>? AddedArtifacts = null,
    string? PassedGateName = null,
    decimal? CostSpentUsd = null,
    string? By = null);
