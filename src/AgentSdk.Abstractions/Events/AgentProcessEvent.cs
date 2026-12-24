using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Abstractions.Events;

/// <summary>
/// Records lifecycle milestones for the underlying harness OS process.
/// </summary>
public sealed record AgentProcessEvent : AgentEvent
{
    /// <summary>Gets the lifecycle phase (<c>"spawned"</c>, <c>"ready"</c>, <c>"reattached"</c>, or <c>"exited"</c>).</summary>
    public required string Phase { get; init; }

    /// <summary>Gets the optional operating-system process identifier.</summary>
    public long? ProcessId { get; init; }

    /// <summary>Gets the optional stable OS-level identity of the supervised process.</summary>
    public ProcessIdentity? ProcessIdentity { get; init; }

    /// <summary>Gets the optional provider-native session identifier.</summary>
    public string? VendorSessionId { get; init; }

    /// <summary>Gets the optional CLI version reported during handshake.</summary>
    public string? AgentVersion { get; init; }

    /// <summary>Gets the classified exit reason when <see cref="Phase"/> is <c>"exited"</c>.</summary>
    public ProcessExitReason ExitReason { get; init; }

    /// <summary>Gets the optional OS exit code.</summary>
    public int? ExitCode { get; init; }
}
