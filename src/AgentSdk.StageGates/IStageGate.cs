namespace AgentSdk.StageGates;

/// <summary>
/// Evaluates a candidate workspace, diff, or set of artifacts outside the builder agent process.
/// </summary>
/// <remarks>
/// Implementations provide deterministic external verification independent of builder self-reports
/// and should fail closed (returning <see cref="GateStatus.FailedTerminal"/> or
/// <see cref="GateStatus.FailedRetryable"/>) whenever required inputs, policies, or invariants are missing.
/// </remarks>
public interface IStageGate
{
    /// <summary>Gets the logical name of this stage gate.</summary>
    string Name { get; }

    /// <summary>
    /// Evaluates this gate against <paramref name="context"/>.
    /// </summary>
    /// <param name="context">The evaluation context describing candidate changes and artifacts.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The structured gate verdict.</returns>
    Task<GateVerdict> EvaluateAsync(StageGateContext context, CancellationToken ct = default);
}
