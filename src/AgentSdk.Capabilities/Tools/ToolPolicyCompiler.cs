using System.Collections.Frozen;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Default deterministic compiler translating between canonical tool policies and
/// Claude Code, Antigravity, and Grok Build tool names.
/// </summary>
/// <remarks>
/// <para>
/// <b>Fail-closed compilation:</b> any <see cref="ToolCapability"/> not explicitly allowed (or removed
/// by <see cref="ToolPolicySpec.ReadOnlyWorkspace"/>) is expanded into <see cref="CompiledLaunchToolPolicy.DisallowedTools"/>.
/// Denied <see cref="ToolCapability.McpAccess"/> without explicit server names emits the wildcard <c>mcp__*</c>.
/// </para>
/// <para>
/// <b>Cross-provider normalization:</b> <see cref="MapRawToolName"/> maps <c>mcp__*</c> prefixes and
/// Antigravity's (<c>agy</c>) <c>call_mcp_tool</c> wrapper to <see cref="CanonicalToolKind.McpTool"/>,
/// and accepts <c>grok 1.0.116</c> native aliases (<c>run_terminal_command</c>, <c>search_replace</c>,
/// <c>list_dir</c>, and <c>use_tool</c>) in addition to standard Grok tool names.
/// </para>
/// </remarks>
public sealed class ToolPolicyCompiler : IToolPolicyCompiler
{
    private static readonly ToolCapability[] AllCapabilities =
    [
        ToolCapability.FileRead,
        ToolCapability.FileSearch,
        ToolCapability.FileWrite,
        ToolCapability.ShellExec,
        ToolCapability.WebFetch,
        ToolCapability.WebSearch,
        ToolCapability.McpAccess,
        ToolCapability.ToolDiscovery,
        ToolCapability.SkillInvoke,
        ToolCapability.Subagent,
    ];

    private static readonly ToolCapability[] BuiltInCapabilities =
    [
        ToolCapability.FileRead,
        ToolCapability.FileSearch,
        ToolCapability.FileWrite,
        ToolCapability.ShellExec,
        ToolCapability.WebFetch,
        ToolCapability.WebSearch,
    ];

    private static readonly FrozenDictionary<string, CanonicalToolKind> s_claudeTools =
        new Dictionary<string, CanonicalToolKind>(StringComparer.OrdinalIgnoreCase)
        {
            ["Read"] = CanonicalToolKind.FileRead,
            ["Grep"] = CanonicalToolKind.FileSearch,
            ["Glob"] = CanonicalToolKind.FileSearch,
            ["LS"] = CanonicalToolKind.FileSearch,
            ["Edit"] = CanonicalToolKind.FileWrite,
            ["Write"] = CanonicalToolKind.FileWrite,
            ["MultiEdit"] = CanonicalToolKind.FileWrite,
            ["NotebookEdit"] = CanonicalToolKind.FileWrite,
            ["Bash"] = CanonicalToolKind.ShellExec,
            ["WebFetch"] = CanonicalToolKind.WebFetch,
            ["WebSearch"] = CanonicalToolKind.WebSearch,
            ["ToolSearch"] = CanonicalToolKind.ToolDiscovery,
            ["Skill"] = CanonicalToolKind.SkillInvoke,
            ["Agent"] = CanonicalToolKind.Subagent,
            ["Task"] = CanonicalToolKind.Subagent,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, CanonicalToolKind> s_antigravityTools =
        new Dictionary<string, CanonicalToolKind>(StringComparer.OrdinalIgnoreCase)
        {
            ["read_file"] = CanonicalToolKind.FileRead,
            ["view_file"] = CanonicalToolKind.FileRead,
            ["grep_search"] = CanonicalToolKind.FileSearch,
            ["find_by_name"] = CanonicalToolKind.FileSearch,
            ["list_dir"] = CanonicalToolKind.FileSearch,
            ["edit_file"] = CanonicalToolKind.FileWrite,
            ["write_file"] = CanonicalToolKind.FileWrite,
            ["write_to_file"] = CanonicalToolKind.FileWrite,
            ["replace_file_content"] = CanonicalToolKind.FileWrite,
            ["run_command"] = CanonicalToolKind.ShellExec,
            ["fetch_url"] = CanonicalToolKind.WebFetch,
            ["read_url_content"] = CanonicalToolKind.WebFetch,
            ["web_fetch"] = CanonicalToolKind.WebFetch,
            ["search_web"] = CanonicalToolKind.WebSearch,
            ["call_mcp_tool"] = CanonicalToolKind.McpTool,
            ["invoke_subagent"] = CanonicalToolKind.Subagent,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // Includes grok 1.0.116 native aliases: run_terminal_command, search_replace, list_dir, use_tool.
    private static readonly FrozenDictionary<string, CanonicalToolKind> s_grokTools =
        new Dictionary<string, CanonicalToolKind>(StringComparer.OrdinalIgnoreCase)
        {
            ["read_file"] = CanonicalToolKind.FileRead,
            ["read"] = CanonicalToolKind.FileRead,
            ["grep"] = CanonicalToolKind.FileSearch,
            ["grep_search"] = CanonicalToolKind.FileSearch,
            ["glob"] = CanonicalToolKind.FileSearch,
            ["find_by_name"] = CanonicalToolKind.FileSearch,
            ["list_files"] = CanonicalToolKind.FileSearch,
            ["list_dir"] = CanonicalToolKind.FileSearch,
            ["edit_file"] = CanonicalToolKind.FileWrite,
            ["write_file"] = CanonicalToolKind.FileWrite,
            ["edit"] = CanonicalToolKind.FileWrite,
            ["write"] = CanonicalToolKind.FileWrite,
            ["search_replace"] = CanonicalToolKind.FileWrite,
            ["bash"] = CanonicalToolKind.ShellExec,
            ["shell"] = CanonicalToolKind.ShellExec,
            ["run_command"] = CanonicalToolKind.ShellExec,
            ["run_terminal_command"] = CanonicalToolKind.ShellExec,
            ["use_tool"] = CanonicalToolKind.McpTool,
            ["search_tool"] = CanonicalToolKind.ToolDiscovery,
            ["spawn_subagent"] = CanonicalToolKind.Subagent,
            ["web_fetch"] = CanonicalToolKind.WebFetch,
            ["fetch_url"] = CanonicalToolKind.WebFetch,
            ["web_search"] = CanonicalToolKind.WebSearch,
            ["search_web"] = CanonicalToolKind.WebSearch,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public CompiledLaunchToolPolicy Compile(
        AgentProviderId provider,
        ToolPolicySpec policy,
        IReadOnlyList<string>? extraAllowedShellPrefixes = null,
        IReadOnlyList<string>? mcpServerNames = null)
    {
        ArgumentNullException.ThrowIfNull(policy);

        (HashSet<ToolCapability> allowed, HashSet<ToolCapability> denied) = ResolveCapabilitySets(policy);
        string[] sortedMcpServers = mcpServerNames is { Count: > 0 }
            ? SortUnique(mcpServerNames)
            : [];

        (SortedSet<string> allowedTools, SortedSet<string> disallowedTools) =
            ExpandToolSets(provider, allowed, denied, sortedMcpServers);

        List<string> shellPrefixes = [.. policy.AllowedShellPrefixes];
        if (extraAllowedShellPrefixes is { Count: > 0 })
        {
            shellPrefixes.AddRange(extraAllowedShellPrefixes);
        }

        bool disableWebSearch = !allowed.Contains(ToolCapability.WebSearch);
        (bool disableBuiltInTools, string[]? allowedBuiltInTools) =
            ComputeBuiltInToolSubset(provider, allowed);

        return new CompiledLaunchToolPolicy(
            AllowedTools: [.. allowedTools],
            DisallowedTools: [.. disallowedTools],
            AllowedShellPrefixes: SortUnique(shellPrefixes),
            DeniedShellPatterns: SortUnique(policy.DeniedShellPatterns),
            ProtectedPaths: SortUnique(policy.ProtectedPaths),
            ReadOnlyWorkspace: policy.ReadOnlyWorkspace,
            DisableWebSearch: disableWebSearch)
        {
            DisableBuiltInTools = disableBuiltInTools,
            AllowedBuiltInTools = allowedBuiltInTools,
        };
    }

    private static (HashSet<ToolCapability> Allowed, HashSet<ToolCapability> Denied) ResolveCapabilitySets(ToolPolicySpec policy)
    {
        HashSet<ToolCapability> denied = [.. policy.Denied];
        if (policy.ReadOnlyWorkspace)
        {
            denied.Add(ToolCapability.FileWrite);
        }

        HashSet<ToolCapability> allowed = [];
        foreach (ToolCapability capability in policy.Allowed)
        {
            if (!denied.Contains(capability))
            {
                allowed.Add(capability);
            }
        }

        // MCP-enabled personas may use deferred tool discovery (ToolSearch / search_tool) unless explicitly denied.
        if (allowed.Contains(ToolCapability.McpAccess) && !denied.Contains(ToolCapability.ToolDiscovery))
        {
            allowed.Add(ToolCapability.ToolDiscovery);
        }

        // Any capability not explicitly allowed is added to denied when policy specifies an allowlist.
        foreach (ToolCapability capability in AllCapabilities)
        {
            if (!allowed.Contains(capability))
            {
                denied.Add(capability);
            }
        }

        return (allowed, denied);
    }

    private static (bool DisableAll, string[]? AllowedSubset) ComputeBuiltInToolSubset(
        AgentProviderId provider,
        HashSet<ToolCapability> allowed)
    {
        int grantedBuiltIns = 0;
        foreach (ToolCapability capability in BuiltInCapabilities)
        {
            if (allowed.Contains(capability))
            {
                grantedBuiltIns++;
            }
        }

        if (grantedBuiltIns == 0)
        {
            return (true, []);
        }

        if (grantedBuiltIns == BuiltInCapabilities.Length)
        {
            return (false, null);
        }

        SortedSet<string> subset = new(StringComparer.Ordinal);
        foreach (ToolCapability capability in allowed)
        {
            if (capability == ToolCapability.McpAccess)
            {
                continue;
            }

            foreach (string name in ExpandCapability(provider, capability, [], isDeny: false))
            {
                subset.Add(name);
            }
        }

        return (false, [.. subset]);
    }

    private static (SortedSet<string> Allowed, SortedSet<string> Disallowed) ExpandToolSets(
        AgentProviderId provider,
        HashSet<ToolCapability> allowed,
        HashSet<ToolCapability> denied,
        string[] sortedMcpServers)
    {
        SortedSet<string> allowedTools = new(StringComparer.Ordinal);
        foreach (ToolCapability capability in allowed)
        {
            foreach (string name in ExpandCapability(provider, capability, sortedMcpServers, isDeny: false))
            {
                allowedTools.Add(name);
            }
        }

        SortedSet<string> disallowedTools = new(StringComparer.Ordinal);
        foreach (ToolCapability capability in denied)
        {
            foreach (string name in ExpandCapability(provider, capability, sortedMcpServers, isDeny: true))
            {
                if (!allowedTools.Contains(name))
                {
                    disallowedTools.Add(name);
                }
            }
        }

        return (allowedTools, disallowedTools);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Recognizes <c>mcp__*</c> prefixes across providers and Antigravity's <c>call_mcp_tool</c>
    /// dispatch tool before delegating to provider-specific alias tables.
    /// </remarks>
    public CanonicalToolKind MapRawToolName(AgentProviderId provider, string rawToolName)
    {
        if (string.IsNullOrWhiteSpace(rawToolName))
        {
            return CanonicalToolKind.Unknown;
        }

        string name = rawToolName.Trim();
        if (name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "call_mcp_tool", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.McpTool;
        }

        if (provider == AgentProviderId.Claude)
        {
            return MapClaudeTool(name);
        }

        if (provider == AgentProviderId.Antigravity)
        {
            return MapAntigravityTool(name);
        }

        if (provider == AgentProviderId.Grok)
        {
            return MapGrokTool(name);
        }

        return MapFallbackTool(name);
    }

    /// <inheritdoc />
    public ToolCapability? MapToCapability(CanonicalToolKind kind) => kind switch
    {
        CanonicalToolKind.FileRead => ToolCapability.FileRead,
        CanonicalToolKind.FileSearch => ToolCapability.FileSearch,
        CanonicalToolKind.FileWrite => ToolCapability.FileWrite,
        CanonicalToolKind.ShellExec => ToolCapability.ShellExec,
        CanonicalToolKind.WebFetch => ToolCapability.WebFetch,
        CanonicalToolKind.WebSearch => ToolCapability.WebSearch,
        CanonicalToolKind.McpTool => ToolCapability.McpAccess,
        CanonicalToolKind.ToolDiscovery => ToolCapability.ToolDiscovery,
        CanonicalToolKind.SkillInvoke => ToolCapability.SkillInvoke,
        CanonicalToolKind.Subagent => ToolCapability.Subagent,
        _ => null,
    };

    private static string[] ExpandCapability(
        AgentProviderId provider,
        ToolCapability capability,
        string[] sortedMcpServers,
        bool isDeny)
    {
        if (capability == ToolCapability.McpAccess)
        {
            return ExpandMcpCapability(sortedMcpServers, isDeny);
        }

        if (provider == AgentProviderId.Claude)
        {
            return ExpandClaudeCapability(capability);
        }

        if (provider == AgentProviderId.Antigravity)
        {
            return ExpandAntigravityCapability(capability);
        }

        if (provider == AgentProviderId.Grok)
        {
            // Verified against grok 1.0.116 fixtures & 14-headless-mode.md (use_tool is mapped via MapGrokTool / mcp__*).
            return ExpandGrokCapability(capability);
        }

        return [];
    }

    private static string[] ExpandMcpCapability(string[] sortedMcpServers, bool isDeny)
    {
        if (sortedMcpServers.Length == 0)
        {
            return isDeny ? ["mcp__*"] : [];
        }

        string[] mcpNames = new string[sortedMcpServers.Length];
        for (int i = 0; i < sortedMcpServers.Length; i++)
        {
            mcpNames[i] = string.Concat("mcp__", sortedMcpServers[i], "__*");
        }

        return mcpNames;
    }

    private static string[] ExpandClaudeCapability(ToolCapability capability) => capability switch
    {
        ToolCapability.FileRead => ["Read"],
        ToolCapability.FileSearch => ["Glob", "Grep"],
        ToolCapability.FileWrite => ["Edit", "NotebookEdit", "Write"],
        ToolCapability.ShellExec => ["Bash"],
        ToolCapability.WebFetch => ["WebFetch"],
        ToolCapability.WebSearch => ["WebSearch"],
        ToolCapability.ToolDiscovery => ["ToolSearch"],
        ToolCapability.SkillInvoke => ["Skill"],
        ToolCapability.Subagent => ["Agent", "Task"],
        _ => [],
    };

    private static string[] ExpandAntigravityCapability(ToolCapability capability) => capability switch
    {
        ToolCapability.FileRead => ["read_file"],
        ToolCapability.FileSearch => ["find_by_name", "grep_search"],
        ToolCapability.FileWrite => ["edit_file", "write_file"],
        ToolCapability.ShellExec => ["run_command"],
        ToolCapability.WebFetch => ["fetch_url"],
        ToolCapability.WebSearch => ["search_web"],
        ToolCapability.Subagent => ["invoke_subagent"],
        _ => [],
    };

    private static string[] ExpandGrokCapability(ToolCapability capability) => capability switch
    {
        ToolCapability.FileRead => ["read_file"],
        ToolCapability.FileSearch => ["grep", "list_dir"],
        ToolCapability.FileWrite => ["search_replace"],
        ToolCapability.ShellExec => ["run_terminal_command"],
        ToolCapability.WebFetch => ["web_fetch"],
        ToolCapability.WebSearch => ["web_search"],
        ToolCapability.ToolDiscovery => ["search_tool"],
        ToolCapability.Subagent => ["spawn_subagent"],
        _ => [],
    };

    private static CanonicalToolKind MapClaudeTool(string name) =>
        s_claudeTools.GetValueOrDefault(name, CanonicalToolKind.Unknown);

    private static CanonicalToolKind MapAntigravityTool(string name) =>
        s_antigravityTools.GetValueOrDefault(name, CanonicalToolKind.Unknown);

    private static CanonicalToolKind MapGrokTool(string name) =>
        s_grokTools.GetValueOrDefault(name, CanonicalToolKind.Unknown);

    private static CanonicalToolKind MapFallbackTool(string name)
    {
        CanonicalToolKind claude = MapClaudeTool(name);
        if (claude != CanonicalToolKind.Unknown)
        {
            return claude;
        }

        CanonicalToolKind agy = MapAntigravityTool(name);
        if (agy != CanonicalToolKind.Unknown)
        {
            return agy;
        }

        return MapGrokTool(name);
    }

    private static string[] SortUnique(IReadOnlyList<string> values)
    {
        SortedSet<string> set = new(StringComparer.Ordinal);
        foreach (string value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                set.Add(value.Trim());
            }
        }

        return [.. set];
    }
}
