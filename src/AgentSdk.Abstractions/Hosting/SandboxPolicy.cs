namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Defines filesystem, network, and syscall isolation constraints for a sandboxed agent process.
/// </summary>
public sealed record SandboxPolicy
{
    /// <summary>Gets a value indicating whether launching fails if sandbox isolation is unavailable.</summary>
    public bool RequireIsolation { get; init; } = true;

    /// <summary>Gets the network isolation mode applied to the sandboxed process.</summary>
    public SandboxNetworkMode NetworkMode { get; init; } = SandboxNetworkMode.None;

    /// <summary>Gets a value indicating whether Git metadata directories should be mounted read-only.</summary>
    public bool ReadOnlyGitMetadata { get; init; } = true;

    /// <summary>Gets the list of egress hostnames permitted when using proxy allowlist networking.</summary>
    public IReadOnlyList<string> AllowedEgressHosts { get; init; } = [];

    /// <summary>Gets the list of loopback TCP ports permitted when using loopback-only networking.</summary>
    public IReadOnlyList<int> AllowedLoopbackPorts { get; init; } = [];

    /// <summary>Gets additional host paths to expose read-only inside the sandbox.</summary>
    public IReadOnlyList<string> ExtraReadOnlyPaths { get; init; } = [];

    /// <summary>Gets additional host paths to expose writable inside the sandbox.</summary>
    public IReadOnlyList<string> ExtraWritablePaths { get; init; } = [];

    /// <summary>Gets host paths explicitly denied from read access inside the sandbox.</summary>
    public IReadOnlyList<string> DeniedReadPaths { get; init; } = [];

    /// <summary>Gets a value indicating whether seccomp syscall filtering should be enabled.</summary>
    public bool EnableSeccomp { get; init; } = true;

    /// <summary>Gets a value indicating whether access to host Unix domain sockets should be blocked.</summary>
    public bool BlockHostUnixSockets { get; init; } = true;

    /// <summary>Gets the optional Unix socket path for proxy-mediated egress traffic.</summary>
    public string? ProxySocketPath { get; init; }
}
