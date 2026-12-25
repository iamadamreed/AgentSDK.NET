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
    ];

    /// <inheritdoc />
    public CompiledLaunchToolPolicy Compile(
        AgentProviderId provider,
        ToolPolicySpec policy,
        IReadOnlyList<string>? extraAllowedShellPrefixes = null,
        IReadOnlyList<string>? mcpServerNames = null)
    {
        ArgumentNullException.ThrowIfNull(policy);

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

        // Any capability not explicitly allowed is added to denied when policy specifies an allowlist.
        foreach (ToolCapability capability in AllCapabilities)
        {
            if (!allowed.Contains(capability))
            {
                denied.Add(capability);
            }
        }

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

        return new CompiledLaunchToolPolicy(
            AllowedTools: [.. allowedTools],
            DisallowedTools: [.. disallowedTools],
            AllowedShellPrefixes: SortUnique(shellPrefixes),
            DeniedShellPatterns: SortUnique(policy.DeniedShellPatterns),
            ProtectedPaths: SortUnique(policy.ProtectedPaths),
            ReadOnlyWorkspace: policy.ReadOnlyWorkspace,
            DisableWebSearch: disableWebSearch);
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
        _ => [],
    };

    private static CanonicalToolKind MapClaudeTool(string name)
    {
        if (name.Equals("Read", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileRead;
        }

        if (name.Equals("Grep", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Glob", StringComparison.OrdinalIgnoreCase)
            || name.Equals("LS", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileSearch;
        }

        if (name.Equals("Edit", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Write", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MultiEdit", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NotebookEdit", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileWrite;
        }

        if (name.Equals("Bash", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.ShellExec;
        }

        if (name.Equals("WebFetch", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.WebFetch;
        }

        if (name.Equals("WebSearch", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.WebSearch;
        }

        return CanonicalToolKind.Unknown;
    }

    private static CanonicalToolKind MapAntigravityTool(string name)
    {
        if (name.Equals("read_file", StringComparison.OrdinalIgnoreCase)
            || name.Equals("view_file", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileRead;
        }

        if (name.Equals("grep_search", StringComparison.OrdinalIgnoreCase)
            || name.Equals("find_by_name", StringComparison.OrdinalIgnoreCase)
            || name.Equals("list_dir", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileSearch;
        }

        if (name.Equals("edit_file", StringComparison.OrdinalIgnoreCase)
            || name.Equals("write_file", StringComparison.OrdinalIgnoreCase)
            || name.Equals("write_to_file", StringComparison.OrdinalIgnoreCase)
            || name.Equals("replace_file_content", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileWrite;
        }

        if (name.Equals("run_command", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.ShellExec;
        }

        if (name.Equals("fetch_url", StringComparison.OrdinalIgnoreCase)
            || name.Equals("read_url_content", StringComparison.OrdinalIgnoreCase)
            || name.Equals("web_fetch", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.WebFetch;
        }

        if (name.Equals("search_web", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.WebSearch;
        }

        return CanonicalToolKind.Unknown;
    }

    // Includes grok 1.0.116 native aliases: run_terminal_command, search_replace, list_dir, use_tool.
    private static CanonicalToolKind MapGrokTool(string name)
    {
        if (name.Equals("read_file", StringComparison.OrdinalIgnoreCase)
            || name.Equals("read", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileRead;
        }

        if (name.Equals("grep", StringComparison.OrdinalIgnoreCase)
            || name.Equals("grep_search", StringComparison.OrdinalIgnoreCase)
            || name.Equals("glob", StringComparison.OrdinalIgnoreCase)
            || name.Equals("find_by_name", StringComparison.OrdinalIgnoreCase)
            || name.Equals("list_files", StringComparison.OrdinalIgnoreCase)
            || name.Equals("list_dir", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileSearch;
        }

        if (name.Equals("edit_file", StringComparison.OrdinalIgnoreCase)
            || name.Equals("write_file", StringComparison.OrdinalIgnoreCase)
            || name.Equals("edit", StringComparison.OrdinalIgnoreCase)
            || name.Equals("write", StringComparison.OrdinalIgnoreCase)
            || name.Equals("search_replace", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.FileWrite;
        }

        if (name.Equals("bash", StringComparison.OrdinalIgnoreCase)
            || name.Equals("shell", StringComparison.OrdinalIgnoreCase)
            || name.Equals("run_command", StringComparison.OrdinalIgnoreCase)
            || name.Equals("run_terminal_command", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.ShellExec;
        }

        if (name.Equals("use_tool", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.McpTool;
        }

        if (name.Equals("web_fetch", StringComparison.OrdinalIgnoreCase)
            || name.Equals("fetch_url", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.WebFetch;
        }

        if (name.Equals("web_search", StringComparison.OrdinalIgnoreCase)
            || name.Equals("search_web", StringComparison.OrdinalIgnoreCase))
        {
            return CanonicalToolKind.WebSearch;
        }

        return CanonicalToolKind.Unknown;
    }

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
