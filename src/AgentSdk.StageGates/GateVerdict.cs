namespace AgentSdk.StageGates;

/// <summary>
/// Represents the complete verdict returned by evaluating an <see cref="IStageGate"/>.
/// </summary>
/// <param name="GateName">The name of the gate that produced this verdict.</param>
/// <param name="Status">The overall gate evaluation status.</param>
/// <param name="Findings">Structured findings emitted during evaluation.</param>
/// <param name="DurationMs">Elapsed evaluation duration in milliseconds.</param>
/// <param name="Summary">Optional concise human-readable summary of the verdict.</param>
public sealed record GateVerdict(
    string GateName,
    GateStatus Status,
    IReadOnlyList<GateFinding> Findings,
    long DurationMs,
    string? Summary = null);
