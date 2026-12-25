using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Immutable SHA-256 binary and model-catalog pin entry for a harness CLI executable.
/// </summary>
public sealed record CliPinEntry
{
    /// <summary>Gets the coding-agent provider identifier (for example <c>claude</c>, <c>grok</c>, or <c>antigravity</c>).</summary>
    public required AgentProviderId Provider { get; init; }

    /// <summary>Gets the canonical CLI executable name (for example <c>claude</c>, <c>grok</c>, or <c>agy</c>).</summary>
    public required string ExecutableName { get; init; }

    /// <summary>Gets the expected lowercase hexadecimal SHA-256 digest of the verified binary.</summary>
    public required string ExpectedSha256 { get; init; }

    /// <summary>Gets the optional pinned CLI version string verified when an actual version is supplied.</summary>
    public string? ExpectedVersion { get; init; }

    /// <summary>Gets the optional explicit absolute path to the verified binary outside auto-updater directories.</summary>
    public string? ResolvedPath { get; init; }

    /// <summary>Gets the active (allowed) model identifiers declared for this pinned CLI release.</summary>
    public IReadOnlyList<string> ActiveModels { get; init; } = [];

    /// <summary>Gets the deprecated model identifiers rejected before launching a turn.</summary>
    public IReadOnlyList<string> DeprecatedModels { get; init; } = [];
}
