namespace AgentSdk.StageGates;

/// <summary>
/// Structured summary extracted from TRX XML, MTP/TUnit/VSTest text, or <c>go test -json</c> output.
/// </summary>
internal sealed record TestResultSummary(
    string Format,
    int Total,
    int Executed,
    int Passed,
    int Failed,
    int Skipped,
    IReadOnlyList<string> SkippedNames,
    IReadOnlyList<string> FailedNames);
