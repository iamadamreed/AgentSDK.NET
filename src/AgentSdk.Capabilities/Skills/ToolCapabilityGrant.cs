using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Capabilities.Skills;

/// <summary>
/// Canonical tool capability grant requested by a skill package.
/// </summary>
/// <param name="Capability">The canonical tool capability category.</param>
/// <param name="Pattern">Optional normalized command prefix or resource pattern.</param>
/// <param name="RawDeclaration">Optional original vendor declaration prior to normalization.</param>
public sealed record ToolCapabilityGrant(
    ToolCapability Capability,
    string? Pattern = null,
    string? RawDeclaration = null);
