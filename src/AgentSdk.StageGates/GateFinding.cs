namespace AgentSdk.StageGates;

/// <summary>
/// Describes a structured diagnostic or policy finding produced by a stage gate.
/// </summary>
/// <param name="Check">The identifier of the check that emitted this finding.</param>
/// <param name="Severity">The severity level (for example <c>"error"</c> or <c>"warning"</c>).</param>
/// <param name="Path">Optional file or artifact path associated with the finding.</param>
/// <param name="Line">Optional 1-based line number associated with the finding.</param>
/// <param name="Message">Human- and agent-readable description of the finding.</param>
public sealed record GateFinding(
    string Check,
    string Severity,
    string? Path,
    int? Line,
    string Message);
