namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Canonical tool permission policy declared by an agent definition.
/// </summary>
public sealed record ToolPolicySpec
{
    /// <summary>Gets the allowed canonical tool capabilities.</summary>
    public IReadOnlyList<ToolCapability> Allowed { get; init; } = [];

    /// <summary>Gets the explicitly denied canonical tool capabilities.</summary>
    public IReadOnlyList<ToolCapability> Denied { get; init; } = [];

    /// <summary>Gets allowed shell command prefixes enforced across providers.</summary>
    public IReadOnlyList<string> AllowedShellPrefixes { get; init; } = [];

    /// <summary>Gets denied shell command patterns enforced at runtime.</summary>
    public IReadOnlyList<string> DeniedShellPatterns { get; init; } = [];

    /// <summary>Gets workspace-relative glob patterns for protected paths that cannot be modified.</summary>
    public IReadOnlyList<string> ProtectedPaths { get; init; } = [];

    /// <summary>
    /// Gets a value indicating whether default protected paths
    /// (<c>.git/**</c>, <c>.claude/**</c>, <c>.gemini/**</c>, <c>.vscode/**</c>) are enforced.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool IncludeDefaultProtectedPaths { get; init; } = true;

    /// <summary>Gets a value indicating whether the workspace must remain read-only.</summary>
    public bool ReadOnlyWorkspace { get; init; }
}
