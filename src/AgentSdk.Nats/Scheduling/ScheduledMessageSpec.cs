namespace AgentSdk.Nats.Scheduling;

/// <summary>
/// Immutable specification for a JetStream scheduled message published into
/// <c>&lt;P&gt;_SCHEDULES</c> with <c>AllowMsgSchedules = true</c>.
/// </summary>
public sealed record ScheduledMessageSpec
{
    /// <summary>Gets the unique identifier for this scheduled message.</summary>
    public required string ScheduleId { get; init; }

    /// <summary>Gets the target NATS subject that will receive the payload on release.</summary>
    public required string TargetSubject { get; init; }

    /// <summary>Gets the UTC release timestamp formatted into <c>Nats-Schedule: @at &lt;rfc3339&gt;</c>.</summary>
    public required DateTimeOffset ReleaseAtUtc { get; init; }

    /// <summary>Gets the optional JetStream <c>Nats-Schedule-TTL</c> duration applied to the scheduled message.</summary>
    public TimeSpan? Ttl { get; init; }

    /// <summary>Gets the exact raw payload bytes to release when the schedule fires or is verified.</summary>
    public required ReadOnlyMemory<byte> Payload { get; init; }
}
