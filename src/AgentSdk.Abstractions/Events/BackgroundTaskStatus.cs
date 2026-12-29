namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Lifecycle status of an in-harness background task.
/// </summary>
public enum BackgroundTaskStatus
{
    /// <summary>Status was not specified or unrecognized on the wire.</summary>
    Unspecified = 0,

    /// <summary>The background task is currently executing.</summary>
    Running = 1,

    /// <summary>The background task completed successfully.</summary>
    Completed = 2,

    /// <summary>The background task terminated with a failure.</summary>
    Failed = 3,

    /// <summary>The background task was stopped or cancelled.</summary>
    Stopped = 4,
}
