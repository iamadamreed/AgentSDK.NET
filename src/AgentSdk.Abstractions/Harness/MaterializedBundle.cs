namespace AgentSdk.Abstractions.Harness;

/// <summary>
/// Describes an isolated per-session capability bundle staged outside the target git repository.
/// </summary>
/// <param name="RootDirectory">Root directory containing materialized session artifacts.</param>
/// <param name="PluginDirectory">Optional plugin directory for harnesses loading plugin bundles.</param>
/// <param name="SkillBinDirectory">Optional directory prepended to <c>PATH</c> for skill wrapper binaries.</param>
/// <param name="AgentsFilePath">Optional path to compiled agent definitions JSON/Markdown.</param>
/// <param name="McpConfigPath">Optional path to compiled MCP configuration JSON.</param>
/// <param name="ExtraEnvironment">Additional non-secret environment variables exported to the harness.</param>
public sealed record MaterializedBundle(
    string RootDirectory,
    string? PluginDirectory,
    string? SkillBinDirectory,
    string? AgentsFilePath,
    string? McpConfigPath,
    IReadOnlyDictionary<string, string> ExtraEnvironment);
