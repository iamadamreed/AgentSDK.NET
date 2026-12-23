namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Describes a host CLI toolchain discovered by <see cref="WorkerToolchainProbe"/>.
/// </summary>
/// <param name="Name">The executable name.</param>
/// <param name="Version">The detected version string.</param>
/// <param name="ResolvedPath">The resolved absolute path on disk.</param>
public sealed record InstalledToolchain(string Name, string Version, string ResolvedPath);
