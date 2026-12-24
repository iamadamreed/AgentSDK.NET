namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Complete, self-contained specification for launching an isolated agent CLI process.
/// </summary>
/// <remarks>
/// <see cref="Environment"/> represents the entire child environment (hosts must clear inherited variables before applying it).
/// <see cref="PreLaunchFiles"/> are staged atomically before spawning so the child never observes partial configuration.
/// </remarks>
public sealed record AgentLaunchPlan
{
    /// <summary>Gets the resolved absolute executable path.</summary>
    public required string ExecutablePath { get; init; }

    /// <summary>Gets the discrete command-line arguments.</summary>
    public required IReadOnlyList<string> Arguments { get; init; }

    /// <summary>Gets the working directory for the child process.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Gets the complete clean environment dictionary built from scratch.</summary>
    public required IReadOnlyDictionary<string, string> Environment { get; init; }

    /// <summary>Gets per-session files written atomically before launch.</summary>
    public IReadOnlyDictionary<string, ReadOnlyMemory<byte>> PreLaunchFiles { get; init; }
        = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);

    /// <summary>Gets secret bindings delivered via file descriptor or restricted file.</summary>
    public IReadOnlyList<CredentialBinding> Credentials { get; init; } = [];

    /// <summary>Gets the optional containment, resource limit, and backpressure policy for this launch.</summary>
    public ProcessContainmentPolicy? Containment { get; init; }
}
