namespace AgentSdk.Statechart;

/// <summary>
/// Result of evaluating whether a proposed transition choice is currently legal.
/// </summary>
/// <param name="Accepted">True when the input transitions the machine successfully.</param>
/// <param name="NextStateId">The resulting primary state identifier when accepted; otherwise <see langword="null"/>.</param>
/// <param name="GuardError">The rejection or guard failure message when not accepted; otherwise <see langword="null"/>.</param>
/// <param name="LegalEvents">The events currently enabled from the evaluated state.</param>
public sealed record ChoiceEvaluationResult(
    bool Accepted,
    string? NextStateId,
    string? GuardError,
    IReadOnlyList<string> LegalEvents);
