namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Provider-specific launch-time tool allow/deny lists compiled from a <see cref="ToolPolicySpec"/>.
/// </summary>
/// <param name="AllowedTools">Sorted, deduplicated provider tool names to allow at launch.</param>
/// <param name="DisallowedTools">Sorted, deduplicated provider tool names to deny at launch.</param>
/// <param name="AllowedShellPrefixes">Sorted, deduplicated shell command prefixes for runtime enforcement.</param>
/// <param name="DeniedShellPatterns">Sorted, deduplicated denied shell command patterns for runtime enforcement.</param>
/// <param name="ProtectedPaths">Sorted, deduplicated protected path patterns for runtime enforcement.</param>
/// <param name="ReadOnlyWorkspace">Whether the workspace must be treated as read-only.</param>
/// <param name="DisableWebSearch">Whether provider-level web search flags should be disabled at launch.</param>
public sealed record CompiledLaunchToolPolicy(
    IReadOnlyList<string> AllowedTools,
    IReadOnlyList<string> DisallowedTools,
    IReadOnlyList<string> AllowedShellPrefixes,
    IReadOnlyList<string> DeniedShellPatterns,
    IReadOnlyList<string> ProtectedPaths,
    bool ReadOnlyWorkspace,
    bool DisableWebSearch = false);
