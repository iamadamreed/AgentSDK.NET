namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Durable event-sourced input envelope appended to <c>&lt;P&gt;_RUN_IN</c> for leaderless Behavior Tree flow folding.
/// </summary>
public sealed record NatsRunInputEnvelope
{
    /// <summary>Gets the root run identifier owning this input stream.</summary>
    public required string RunId { get; init; }

    /// <summary>Gets the idempotency identifier used to derive the JetStream <c>Nats-Msg-Id</c> header.</summary>
    public required string InputId { get; init; }

    /// <summary>Gets the Behavior Tree flow definition identifier associated with this input.</summary>
    public required string DefinitionId { get; init; }

    /// <summary>Gets the Behavior Tree flow definition version associated with this input.</summary>
    public required string DefinitionVersion { get; init; }

    /// <summary>Gets the canonical JSON-serialized <see cref="AgentSdk.BehaviorTree.BehaviorInput"/> payload.</summary>
    public required string InputJson { get; init; }

    /// <summary>Gets the UTC timestamp when this envelope was submitted.</summary>
    public DateTimeOffset SubmittedAtUtc { get; init; }
}
