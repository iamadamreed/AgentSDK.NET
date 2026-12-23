using System.Text.Json.Serialization;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Capabilities.Skills;

/// <summary>
/// Canonical, provider-agnostic skill bundle that can be materialized identically across harnesses.
/// </summary>
public sealed record SkillPackage
{
    /// <summary>Gets the lowercase hyphenated skill name (e.g. <c>bitwarden</c>).</summary>
    public required string Name { get; init; }

    /// <summary>Gets the skill version or content hash.</summary>
    public required string Version { get; init; }

    /// <summary>Gets the progressive-disclosure description injected into initial context.</summary>
    public required string Description { get; init; }

    /// <summary>Gets the normalized Markdown body with vendor preprocessors removed.</summary>
    public required string BodyMarkdown { get; init; }

    /// <summary>Gets canonical tool capability grants required by this skill.</summary>
    public IReadOnlyList<ToolCapabilityGrant> RequiredToolGrants { get; init; } = [];

    /// <summary>Gets CLI toolchains required by this skill.</summary>
    public IReadOnlyList<ToolchainSpec> RequiredToolchains { get; init; } = [];

    /// <summary>Gets host capability tags required for worker placement.</summary>
    public IReadOnlyList<string> RequiredHostCapabilities { get; init; } = [];

    /// <summary>Gets declarative status probes extracted from inline preprocessors.</summary>
    public IReadOnlyList<SkillStatusProbe> StatusProbes { get; init; } = [];

    /// <summary>Gets metadata entries for additional files bundled with this skill.</summary>
    public IReadOnlyList<SkillFileEntry> Files { get; init; } = [];

    /// <summary>Gets raw file bytes keyed by normalized relative path for local disk staging.</summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, ReadOnlyMemory<byte>> FileContents { get; init; }
        = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);

    /// <summary>Gets the lowercase hex SHA-256 content hash of the full skill bundle, when computed.</summary>
    public string? BundleSha256 { get; init; }
}
