namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Containment, lifecycle, and stream backpressure policy for a supervised child process.
/// </summary>
public sealed record ProcessContainmentPolicy
{
    /// <summary>Gets the resource and output limits applied to the child process.</summary>
    public ProcessResourceLimits Limits { get; init; } = new();

    /// <summary>Gets a value indicating whether the child process tree should be terminated when its parent exits.</summary>
    public bool KillOnParentExit { get; init; } = true;

    /// <summary>Gets a value indicating whether the child should be placed in an isolated process group or job object.</summary>
    public bool IsolateProcessGroup { get; init; } = true;

    /// <summary>Gets how long to wait after graceful termination before escalating to a forced kill.</summary>
    public TimeSpan GracefulShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets the bounded channel capacity for buffered stdout lines.</summary>
    public int StdoutChannelCapacity { get; init; } = 256;

    /// <summary>Gets the bounded channel capacity for buffered stderr lines.</summary>
    public int StderrChannelCapacity { get; init; } = 128;
}
