namespace AgentSdk.StageGates;

/// <summary>
/// Evaluates a candidate workspace, diff, or set of artifacts outside the builder agent process.
/// </summary>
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
