namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Authoritative replacement snapshot of currently active background tasks for a session process.
/// </summary>
public sealed record BackgroundTasksChangedEvent : AgentEvent
{
    private readonly IReadOnlyList<BackgroundTaskInfo> _activeTasks = [];

    /// <summary>Gets the full set of currently active background tasks (replace semantics).</summary>
    public required IReadOnlyList<BackgroundTaskInfo> ActiveTasks
    {
        get => _activeTasks;
        init => _activeTasks = value ?? [];
    }
}
