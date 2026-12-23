namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Declares a required host CLI binary and optional SemVer constraint.
/// </summary>
/// <param name="Name">The executable name, such as <c>dotnet</c>, <c>git</c>, or <c>jq</c>.</param>
/// <param name="VersionRange">Optional SemVer range expression, such as <c>&gt;=10.0.0</c>.</param>
public sealed record ToolchainSpec(string Name, string? VersionRange = null);
