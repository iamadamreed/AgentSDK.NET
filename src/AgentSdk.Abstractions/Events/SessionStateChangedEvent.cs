namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Records a session lifecycle state transition.
/// </summary>
public sealed record SessionStateChangedEvent : AgentEvent
{
    /// <summary>Gets the new session state.</summary>
    public required SessionState State { get; init; }

    /// <summary>Gets optional human-readable detail.</summary>
    public string? Detail { get; init; }

    /// <summary>Gets the sleep reason (<c>"idle"</c>, <c>"yield"</c>, <c>"quota"</c>, or <c>"explicit"</c>).</summary>
    public string? SleepReason { get; init; }

    /// <summary>Gets the scheduled wake timestamp when parked for quota backoff.</summary>
    public DateTimeOffset? WakeAtUtc { get; init; }
}
