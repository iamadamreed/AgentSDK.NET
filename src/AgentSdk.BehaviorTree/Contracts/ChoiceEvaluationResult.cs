namespace AgentSdk.BehaviorTree;

/// <summary>
/// Result returned when an agent calls <c>choose_branch</c> to evaluate a candidate cue synchronously.
/// </summary>
/// <param name="Accepted">True when the cue is legal and passed all guards.</param>
/// <param name="NextSummary">Human-readable summary of the resulting active leaf(s) or terminal outcome.</param>
/// <param name="GuardError">Rejection reason when <paramref name="Accepted"/> is false.</param>
/// <param name="LegalCues">Sorted list of currently enabled cues from the state before evaluation.</param>
public sealed record ChoiceEvaluationResult(
    bool Accepted,
    string? NextSummary,
    string? GuardError,
    IReadOnlyList<string> LegalCues);
