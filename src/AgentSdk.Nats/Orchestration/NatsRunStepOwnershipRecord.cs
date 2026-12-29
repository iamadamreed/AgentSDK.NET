namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Per-run, per-node active session ownership record persisted in <c>&lt;P&gt;_META</c>
/// at <c>run.step.&lt;runId&gt;.&lt;nodeId&gt;</c> so resume, fork, and cancel effects route back to the owning worker.
/// </summary>
public sealed record NatsRunStepOwnershipRecord
{
    /// <summary>Gets the root run identifier owning this step.</summary>
    public required string RunId { get; init; }

    /// <summary>Gets the Behavior Tree node identifier owning this session.</summary>
    public required string NodeId { get; init; }

    /// <summary>Gets the session identifier bound to this step.</summary>
    public required string SessionId { get; init; }

    /// <summary>Gets the worker identifier currently owning the session.</summary>
    public required string OwnerWorkerId { get; init; }

    /// <summary>Gets the monotonic worker ownership epoch for fencing stale writes on the same session.</summary>
    public required ulong WorkerEpoch { get; init; }

    /// <summary>Gets the UTC timestamp when this ownership record was last persisted.</summary>
    public required DateTimeOffset UpdatedAtUtc { get; init; }
}
