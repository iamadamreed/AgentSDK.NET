namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Optional statechart checkpoint persisted in <c>&lt;P&gt;_META</c> at <c>run.snap.&lt;runId&gt;</c>
/// to accelerate leaderless replay over long <c>&lt;P&gt;_RUN_IN</c> logs.
/// </summary>
public sealed record NatsStatechartSnapshotRecord
{
    /// <summary>Gets the root run identifier associated with this checkpoint.</summary>
    public required string RunId { get; init; }

    /// <summary>Gets the last <c>&lt;P&gt;_RUN_IN</c> stream sequence incorporated into <see cref="StateJson"/>.</summary>
    public ulong LastFoldedSequence { get; init; }

    /// <summary>Gets the canonical JSON-serialized <see cref="AgentSdk.Statechart.MachineState"/> payload.</summary>
    public required string StateJson { get; init; }

    /// <summary>Gets the UTC timestamp when this checkpoint was persisted.</summary>
    public DateTimeOffset UpdatedAtUtc { get; init; }
}
