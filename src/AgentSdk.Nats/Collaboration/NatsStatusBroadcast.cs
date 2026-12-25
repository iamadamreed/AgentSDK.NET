namespace AgentSdk.Nats.Collaboration;

/// <summary>
/// Volatile status broadcast payload published to <c>&lt;p&gt;.status.&lt;runId&gt;.&lt;sessionId&gt;</c>.
/// </summary>
/// <param name="SessionId">Publishing session identifier.</param>
/// <param name="RunId">Owning run identifier.</param>
/// <param name="Status">Short status token (for example <c>"running"</c>, <c>"blocked"</c>, <c>"done"</c>).</param>
/// <param name="Summary">Human-readable status summary.</param>
/// <param name="ProgressPct">Optional 0..100 completion percentage.</param>
/// <param name="PublishedAtUtc">UTC timestamp when the status snapshot was emitted.</param>
public sealed record NatsStatusBroadcast(
    string SessionId,
    string RunId,
    string Status,
    string Summary,
    int? ProgressPct,
    DateTimeOffset PublishedAtUtc);
