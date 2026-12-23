using System.Globalization;

namespace AgentSdk.StageGates;

/// <summary>
/// Runs a sequence of child <see cref="IStageGate"/> instances, aggregates all findings,
/// and returns the worst observed <see cref="GateStatus"/>.
/// </summary>
/// <remarks>
/// Evaluates every child gate without short-circuiting so callers receive the complete finding set
/// in a single pass. Severity precedence is <see cref="GateStatus.Passed"/> &lt;
/// <see cref="GateStatus.AwaitingHuman"/> &lt; <see cref="GateStatus.FailedRetryable"/> &lt;
/// <see cref="GateStatus.FailedTerminal"/>; unrecognized status values fail closed to
/// <see cref="GateStatus.FailedTerminal"/> rank.
/// </remarks>
public sealed class CompositeStageGate : IStageGate
{
    private readonly IStageGate[] _gates;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="CompositeStageGate"/> class.
    /// </summary>
    /// <param name="name">Logical name for this composite gate.</param>
    /// <param name="gates">Ordered child gates to evaluate sequentially.</param>
    /// <param name="timeProvider">Optional time provider for duration measurement.</param>
    public CompositeStageGate(
        string name,
        IReadOnlyList<IStageGate> gates,
        TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(gates);

        Name = name;
        _gates = [.. gates];
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public async Task<GateVerdict> EvaluateAsync(StageGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        long startTimestamp = _timeProvider.GetTimestamp();
        if (_gates.Length == 0)
        {
            return new GateVerdict(
                Name,
                GateStatus.Passed,
                [],
                GetElapsedMs(startTimestamp),
                "No child gates configured.");
        }

        List<GateFinding> findings = [];
        GateStatus worstStatus = GateStatus.Passed;
        int passedCount = 0;

        foreach (IStageGate gate in _gates)
        {
            ct.ThrowIfCancellationRequested();

            GateVerdict verdict = await gate.EvaluateAsync(context, ct).ConfigureAwait(false);
            if (verdict.Findings.Count > 0)
            {
                findings.AddRange(verdict.Findings);
            }

            if (verdict.Status == GateStatus.Passed)
            {
                passedCount++;
            }

            if (GetSeverityRank(verdict.Status) > GetSeverityRank(worstStatus))
            {
                worstStatus = verdict.Status;
            }
        }

        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"{passedCount}/{_gates.Length} child gates passed; overall status: {worstStatus}.");

        return new GateVerdict(
            Name,
            worstStatus,
            findings,
            GetElapsedMs(startTimestamp),
            summary);
    }

    private long GetElapsedMs(long startTimestamp)
    {
        return (long)_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;
    }

    private static int GetSeverityRank(GateStatus status) => status switch
    {
        GateStatus.Passed => 0,
        GateStatus.AwaitingHuman => 1,
        GateStatus.FailedRetryable => 2,
        GateStatus.FailedTerminal => 3,
        // Unknown GateStatus values fail closed to the highest terminal severity rank.
        _ => 3,
    };
}
