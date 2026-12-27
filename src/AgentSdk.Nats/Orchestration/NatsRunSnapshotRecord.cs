namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Optional Behavior Tree or generic reducer checkpoint persisted in <c>&lt;P&gt;_META</c>
/// at <c>run.snap.&lt;runId&gt;</c> to accelerate leaderless replay over long <c>&lt;P&gt;_RUN_IN</c> logs.
/// </summary>
public sealed record NatsRunSnapshotRecord
{
    /// <summary>Gets the root run identifier associated with this checkpoint.</summary>
    public required string RunId { get; init; }

    /// <summary>Gets the last <c>&lt;P&gt;_RUN_IN</c> stream sequence incorporated into this snapshot.</summary>
    public required ulong LastFoldedSequence { get; init; }

    /// <summary>Gets the optional deterministic SHA-256 hash of the flow definition that produced this snapshot.</summary>
    public string? FlowHash { get; init; }

    /// <summary>Gets the canonical JSON-serialized state payload (empty when <see cref="CompressedStateZstdBase64"/> is populated).</summary>
    public required string StateJson { get; init; }

    /// <summary>Gets the optional base64-encoded Zstandard-compressed UTF-8 state payload (written on .NET 11+ for large states).</summary>
    public string? CompressedStateZstdBase64 { get; init; }

    /// <summary>Gets the UTC timestamp when this checkpoint was persisted.</summary>
    public required DateTimeOffset UpdatedAtUtc { get; init; }
}
