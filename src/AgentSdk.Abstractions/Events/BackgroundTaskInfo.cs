namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Describes a single background task reported by a harness runtime.
/// </summary>
public sealed record BackgroundTaskInfo
{
    /// <summary>Gets the provider-assigned task identifier.</summary>
    public required string TaskId { get; init; }

    /// <summary>Gets the current lifecycle status of the task.</summary>
    public required BackgroundTaskStatus Status { get; init; }

    /// <summary>Gets the optional provider-agnostic task kind descriptor.</summary>
    public string? Kind { get; init; }

    /// <summary>Gets the optional human-readable description of the task.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the optional tool-call identifier that spawned this task.</summary>
    public string? ToolUseId { get; init; }

    /// <summary>Gets the optional UTC timestamp when the task started.</summary>
    public DateTimeOffset? StartedAtUtc { get; init; }

    /// <summary>Gets the optional UTC timestamp when the task completed or stopped.</summary>
    public DateTimeOffset? CompletedAtUtc { get; init; }

    /// <summary>Gets the optional completion summary reported by the harness.</summary>
    public string? Summary { get; init; }
}
