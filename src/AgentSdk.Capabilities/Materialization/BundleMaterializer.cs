using System.Buffers;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Capabilities.Materialization;

/// <summary>
/// Default deterministic implementation of <see cref="IBundleMaterializer"/> that stages
/// isolated session bundles for Claude Code, Antigravity, and Grok Build without polluting
/// the target working directory.
/// </summary>
/// <remarks>
/// <para>
/// <b>Zero-repo-pollution staging:</b> all generated files, skill trees, agent definitions, and
/// provider-consumed <c>mcp_config.json</c> manifests (Claude and Antigravity; Grok receives MCP servers
/// directly via ACP <c>mcpServers</c>) are written strictly under
/// <see cref="BundleMaterializationRequest.ConfigDirectory"/>, leaving the target repository working tree untouched.
/// </para>
/// <para>
/// <b>Determinism:</b> skills, MCP servers, subagents, and JSON/YAML object keys are sorted with
/// <see cref="StringComparer.Ordinal"/>, written with LF line endings and a trailing newline, and
/// emit no timestamps or volatile metadata so harness prompt caches remain stable across restarts.
/// </para>
/// <para>
/// <b>Symlink handling:</b> executable <c>bin/*</c> wrappers declared by skills are symlinked into
/// <c>&lt;configRoot&gt;/skill-bin</c> by <see cref="SkillMaterializer"/>.
/// </para>
/// </remarks>
public sealed class BundleMaterializer : IBundleMaterializer
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly IToolPolicyCompiler _toolPolicyCompiler;

    /// <summary>
    /// Initializes a new instance of <see cref="BundleMaterializer"/>.
    /// </summary>
    /// <param name="toolPolicyCompiler">Optional custom tool policy compiler.</param>
    public BundleMaterializer(IToolPolicyCompiler? toolPolicyCompiler = null)
    {
        _toolPolicyCompiler = toolPolicyCompiler ?? new ToolPolicyCompiler();
    }

    /// <inheritdoc />
    public async Task<BundleMaterializationResult> MaterializeAsync(
        BundleMaterializationRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Agent is null)
        {
            throw new ArgumentException("Request Agent cannot be null.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.ConfigDirectory))
        {
            throw new ArgumentException("Request ConfigDirectory cannot be null or whitespace.", nameof(request));
        }

        ct.ThrowIfCancellationRequested();

        string configRoot = Path.GetFullPath(request.ConfigDirectory);
        Directory.CreateDirectory(configRoot);

        List<SkillPackage> sortedSkills = [.. request.Skills];
        sortedSkills.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        List<CanonicalMcpServer> sortedServers = [.. request.McpServers];
        sortedServers.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        List<AgentPackage> sortedSubagents = [.. request.Subagents];
        sortedSubagents.Sort(static (a, b) => string.CompareOrdinal(a.Slug, b.Slug));

        List<McpServerConfig> resolvedMcpConfigs = ResolveMcpConfigs(sortedServers, request.GatewayEndpoints);
        CompiledLaunchToolPolicy toolPolicy = CompileToolPolicy(request, sortedSkills, resolvedMcpConfigs);

        MaterializedBundle bundle = await MaterializeForProviderAsync(
            request.Provider,
            configRoot,
            sortedSkills,
            resolvedMcpConfigs,
            sortedSubagents,
            _toolPolicyCompiler,
            ct).ConfigureAwait(false);

        return new BundleMaterializationResult(bundle, resolvedMcpConfigs, toolPolicy);
    }

    private CompiledLaunchToolPolicy CompileToolPolicy(
        BundleMaterializationRequest request,
        List<SkillPackage> sortedSkills,
        List<McpServerConfig> resolvedMcpConfigs)
    {
        string[] mcpNames = [.. resolvedMcpConfigs.Select(static s => s.Name)];
        List<string> extraShellPrefixes = [];
        foreach (SkillPackage skill in sortedSkills)
        {
            foreach (ToolCapabilityGrant grant in skill.RequiredToolGrants)
            {
                if (grant.Capability == ToolCapability.ShellExec && !string.IsNullOrWhiteSpace(grant.Pattern))
                {
                    extraShellPrefixes.Add(grant.Pattern);
                }
            }
        }

        return _toolPolicyCompiler.Compile(
            request.Provider,
            request.Agent.Tools,
            extraShellPrefixes,
            mcpNames);
    }

    private static Task<MaterializedBundle> MaterializeForProviderAsync(
        AgentProviderId provider,
        string configRoot,
        List<SkillPackage> sortedSkills,
        List<McpServerConfig> resolvedMcpConfigs,
        List<AgentPackage> sortedSubagents,
        IToolPolicyCompiler toolPolicyCompiler,
        CancellationToken ct)
    {
        if (provider == AgentProviderId.Claude)
        {
            return MaterializeClaudeAsync(configRoot, sortedSkills, resolvedMcpConfigs, sortedSubagents, toolPolicyCompiler, ct);
        }

        if (provider == AgentProviderId.Antigravity)
        {
            return MaterializeAntigravityAsync(configRoot, sortedSkills, resolvedMcpConfigs, sortedSubagents, toolPolicyCompiler, ct);
        }

        if (provider == AgentProviderId.Grok)
        {
            return MaterializeGrokAsync(configRoot, sortedSkills, sortedSubagents, toolPolicyCompiler, ct);
        }

        throw new NotSupportedException($"Unsupported harness provider '{provider}'.");
    }

    private static async Task<MaterializedBundle> MaterializeClaudeAsync(
        string configRoot,
        List<SkillPackage> sortedSkills,
        List<McpServerConfig> resolvedMcpConfigs,
        List<AgentPackage> sortedSubagents,
        IToolPolicyCompiler toolPolicyCompiler,
        CancellationToken ct)
    {
        string claudeDir = Path.Combine(configRoot, "claude");
        string skillsDir = Path.Combine(claudeDir, "skills");
        Directory.CreateDirectory(skillsDir);

        foreach (SkillPackage skill in sortedSkills)
        {
            ct.ThrowIfCancellationRequested();
            SkillMaterializer.Materialize(skill, skillsDir, configRoot);
        }

        string? agentsFilePath = null;
        if (sortedSubagents.Count > 0)
        {
            agentsFilePath = Path.Combine(claudeDir, "agents.json");
            byte[] agentsJson = BuildAgentsJson(AgentProviderId.Claude, sortedSubagents, toolPolicyCompiler);
            await File.WriteAllBytesAsync(agentsFilePath, agentsJson, ct).ConfigureAwait(false);
        }

        string? mcpConfigPath = null;
        if (resolvedMcpConfigs.Count > 0)
        {
            mcpConfigPath = Path.Combine(claudeDir, "mcp_config.json");
            byte[] mcpJson = BuildMcpConfigJson(resolvedMcpConfigs, includeTypeField: true);
            await File.WriteAllBytesAsync(mcpConfigPath, mcpJson, ct).ConfigureAwait(false);
        }

        string? skillBinDir = GetSkillBinDirectoryIfPresent(configRoot);
        SortedDictionary<string, string> env = new(StringComparer.Ordinal)
        {
            [SkillMaterializer.SkillsDirectoryEnvironmentVariable] = skillsDir,
            ["CLAUDE_CONFIG_DIR"] = claudeDir,
        };

        return new MaterializedBundle(
            RootDirectory: configRoot,
            PluginDirectory: null,
            SkillBinDirectory: skillBinDir,
            AgentsFilePath: agentsFilePath,
            McpConfigPath: mcpConfigPath,
            ExtraEnvironment: env);
    }

    private static async Task<MaterializedBundle> MaterializeAntigravityAsync(
        string configRoot,
        List<SkillPackage> sortedSkills,
        List<McpServerConfig> resolvedMcpConfigs,
        List<AgentPackage> sortedSubagents,
        IToolPolicyCompiler toolPolicyCompiler,
        CancellationToken ct)
    {
        string skillsDir = Path.Combine(configRoot, "skills");
        string homeDir = Path.Combine(configRoot, "home");
        string geminiConfigDir = Path.Combine(homeDir, ".gemini", "config");
        Directory.CreateDirectory(skillsDir);
        Directory.CreateDirectory(geminiConfigDir);

        List<string> stagedSkillPaths = [];
        foreach (SkillPackage skill in sortedSkills)
        {
            ct.ThrowIfCancellationRequested();
            string stagedPath = SkillMaterializer.Materialize(skill, skillsDir, configRoot);
            stagedSkillPaths.Add(stagedPath);
        }

        string skillsJsonPath = Path.Combine(geminiConfigDir, "skills.json");
        byte[] skillsJson = BuildAntigravitySkillsJson(skillsDir, sortedSkills, stagedSkillPaths);
        await File.WriteAllBytesAsync(skillsJsonPath, skillsJson, ct).ConfigureAwait(false);

        string? agentsFilePath = null;
        if (sortedSubagents.Count > 0)
        {
            agentsFilePath = Path.Combine(geminiConfigDir, "agents.json");
            byte[] agentsJson = BuildAgentsJson(AgentProviderId.Antigravity, sortedSubagents, toolPolicyCompiler);
            await File.WriteAllBytesAsync(agentsFilePath, agentsJson, ct).ConfigureAwait(false);
        }

        string? mcpConfigPath = null;
        if (resolvedMcpConfigs.Count > 0)
        {
            mcpConfigPath = Path.Combine(geminiConfigDir, "mcp_config.json");
            // Antigravity omits the "type" field in mcp_config.json, unlike Claude.
            byte[] mcpJson = BuildMcpConfigJson(resolvedMcpConfigs, includeTypeField: false);
            await File.WriteAllBytesAsync(mcpConfigPath, mcpJson, ct).ConfigureAwait(false);
        }

        string? skillBinDir = GetSkillBinDirectoryIfPresent(configRoot);
        SortedDictionary<string, string> env = new(StringComparer.Ordinal)
        {
            [SkillMaterializer.SkillsDirectoryEnvironmentVariable] = skillsDir,
            ["HOME"] = homeDir,
        };

        return new MaterializedBundle(
            RootDirectory: configRoot,
            PluginDirectory: null,
            SkillBinDirectory: skillBinDir,
            AgentsFilePath: agentsFilePath,
            McpConfigPath: mcpConfigPath,
            ExtraEnvironment: env);
    }

    private static async Task<MaterializedBundle> MaterializeGrokAsync(
        string configRoot,
        List<SkillPackage> sortedSkills,
        List<AgentPackage> sortedSubagents,
        IToolPolicyCompiler toolPolicyCompiler,
        CancellationToken ct)
    {
        string pluginDir = Path.Combine(configRoot, "plugin");
        string skillsDir = Path.Combine(pluginDir, "skills");
        string grokHomeDir = Path.Combine(configRoot, "grok-home");
        Directory.CreateDirectory(skillsDir);
        Directory.CreateDirectory(grokHomeDir);

        foreach (SkillPackage skill in sortedSkills)
        {
            ct.ThrowIfCancellationRequested();
            SkillMaterializer.Materialize(skill, skillsDir, configRoot);
        }

        string? agentsDir = null;
        if (sortedSubagents.Count > 0)
        {
            agentsDir = Path.Combine(grokHomeDir, "agents");
            Directory.CreateDirectory(agentsDir);

            foreach (AgentPackage subagent in sortedSubagents)
            {
                ct.ThrowIfCancellationRequested();
                ValidateSafeFileName(subagent.Slug);
                string agentPath = EnsureSafeChildWritePath(agentsDir, string.Concat(subagent.Slug, ".md"));
                string agentMarkdown = RenderAgentMarkdown(subagent, toolPolicyCompiler);
                await File.WriteAllTextAsync(agentPath, agentMarkdown, Utf8NoBom, ct).ConfigureAwait(false);
            }
        }

        // Grok receives MCP servers over ACP session/new mcpServers (verified in P-05); do not emit dead grok-home/mcp_config.json.
        string? skillBinDir = GetSkillBinDirectoryIfPresent(configRoot);
        SortedDictionary<string, string> env = new(StringComparer.Ordinal)
        {
            [SkillMaterializer.SkillsDirectoryEnvironmentVariable] = skillsDir,
            ["GROK_HOME"] = grokHomeDir,
        };

        return new MaterializedBundle(
            RootDirectory: configRoot,
            PluginDirectory: pluginDir,
            SkillBinDirectory: skillBinDir,
            AgentsFilePath: agentsDir,
            McpConfigPath: null,
            ExtraEnvironment: env);
    }

    private static List<McpServerConfig> ResolveMcpConfigs(
        List<CanonicalMcpServer> sortedServers,
        IReadOnlyDictionary<string, Uri> gatewayEndpoints)
    {
        List<McpServerConfig> result = new(sortedServers.Count);
        foreach (CanonicalMcpServer server in sortedServers)
        {
            if (gatewayEndpoints.TryGetValue(server.Name, out Uri? gatewayUri))
            {
                // Intentionally omit auth headers: gateway injects credentials strictly in-memory.
                result.Add(new McpServerConfig
                {
                    Name = server.Name,
                    Transport = McpTransportKind.StreamableHttp,
                    Endpoint = gatewayUri,
                    Headers = new Dictionary<string, string>(StringComparer.Ordinal),
                });
                continue;
            }

            if (server.Credentials.Count > 0)
            {
                throw new InvalidOperationException(
                    $"MCP server '{server.Name}' declares credentials and must be routed through a gateway endpoint.");
            }

            switch (server)
            {
                case StdioMcpServer stdio:
                    result.Add(new McpServerConfig
                    {
                        Name = stdio.Name,
                        Transport = McpTransportKind.Stdio,
                        Command = stdio.Command,
                        Args = [.. stdio.Args],
                        Env = ToSortedDictionary(stdio.Env),
                    });
                    break;

                case StreamableHttpMcpServer http:
                    result.Add(new McpServerConfig
                    {
                        Name = http.Name,
                        Transport = McpTransportKind.StreamableHttp,
                        Endpoint = http.Endpoint,
                        Headers = ToSortedDictionary(http.StaticHeaders),
                    });
                    break;

                case LegacySseMcpServer sse:
                    result.Add(new McpServerConfig
                    {
                        Name = sse.Name,
                        Transport = McpTransportKind.LegacySse,
                        Endpoint = sse.SseEndpoint,
                        Headers = ToSortedDictionary(sse.StaticHeaders),
                    });
                    break;
            }
        }

        return result;
    }

    private static byte[] BuildMcpConfigJson(List<McpServerConfig> sortedServers, bool includeTypeField)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer, CreateJsonWriterOptions()))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("mcpServers");

            foreach (McpServerConfig server in sortedServers)
            {
                WriteMcpServerEntry(writer, server, includeTypeField);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return AppendTrailingNewline(buffer.WrittenSpan);
    }

    private static void WriteMcpServerEntry(Utf8JsonWriter writer, McpServerConfig server, bool includeTypeField)
    {
        writer.WriteStartObject(server.Name);

        switch (server.Transport)
        {
            case McpTransportKind.Stdio:
                if (includeTypeField)
                {
                    writer.WriteString("type", "stdio");
                }

                writer.WriteString("command", server.Command ?? string.Empty);
                writer.WriteStartArray("args");
                foreach (string arg in server.Args)
                {
                    writer.WriteStringValue(arg);
                }

                writer.WriteEndArray();
                if (server.Env.Count > 0)
                {
                    WriteSortedStringMap(writer, "env", server.Env);
                }

                break;

            case McpTransportKind.StreamableHttp:
            case McpTransportKind.LegacySse:
                if (includeTypeField)
                {
                    string typeLabel = server.Transport == McpTransportKind.StreamableHttp ? "http" : "sse";
                    writer.WriteString("type", typeLabel);
                }

                writer.WriteString("url", server.Endpoint?.ToString() ?? string.Empty);
                if (server.Headers.Count > 0)
                {
                    WriteSortedStringMap(writer, "headers", server.Headers);
                }

                break;
        }

        writer.WriteEndObject();
    }

    private static byte[] BuildAntigravitySkillsJson(
        string skillsDir,
        List<SkillPackage> sortedSkills,
        List<string> stagedSkillPaths)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer, CreateJsonWriterOptions()))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("skills");
            for (int i = 0; i < sortedSkills.Count; i++)
            {
                SkillPackage skill = sortedSkills[i];
                writer.WriteStartObject();
                writer.WriteString("description", skill.Description);
                writer.WriteString("name", skill.Name);
                writer.WriteString("path", stagedSkillPaths[i]);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteString("skillsDir", skillsDir);
            writer.WriteEndObject();
        }

        return AppendTrailingNewline(buffer.WrittenSpan);
    }

    private static byte[] BuildAgentsJson(
        AgentProviderId provider,
        List<AgentPackage> sortedSubagents,
        IToolPolicyCompiler toolPolicyCompiler)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer, CreateJsonWriterOptions()))
        {
            writer.WriteStartObject();
            foreach (AgentPackage agent in sortedSubagents)
            {
                writer.WriteStartObject(agent.Slug);
                writer.WriteString("description", agent.Description);

                string? model = ResolveSubagentModel(provider, agent.Model);
                if (!string.IsNullOrWhiteSpace(model))
                {
                    writer.WriteString("model", model);
                }

                writer.WriteString("prompt", agent.SystemPrompt);

                List<string> sortedSkills = [.. agent.Skills];
                sortedSkills.Sort(StringComparer.Ordinal);
                if (sortedSkills.Count > 0)
                {
                    WriteStringArray(writer, "skills", sortedSkills);
                }

                CompiledLaunchToolPolicy? compiledTools = CompileSubagentTools(provider, agent, toolPolicyCompiler);
                if (compiledTools is not null)
                {
                    if (compiledTools.AllowedTools.Count > 0)
                    {
                        WriteStringArray(writer, "tools", compiledTools.AllowedTools);
                    }

                    if (compiledTools.DisallowedTools.Count > 0)
                    {
                        WriteStringArray(writer, "disallowedTools", compiledTools.DisallowedTools);
                    }
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return AppendTrailingNewline(buffer.WrittenSpan);
    }

    private static string RenderAgentMarkdown(AgentPackage agent, IToolPolicyCompiler toolPolicyCompiler)
    {
        StringBuilder sb = new();
        sb.Append("---\n");
        sb.Append("description: ").Append(YamlScalarFormatter.Format(agent.Description)).Append('\n');
        AppendYamlList(sb, "disallowedTools", CompileSubagentTools(AgentProviderId.Grok, agent, toolPolicyCompiler)?.DisallowedTools);

        string? model = ResolveSubagentModel(AgentProviderId.Grok, agent.Model);
        if (!string.IsNullOrWhiteSpace(model))
        {
            sb.Append("model: ").Append(YamlScalarFormatter.Format(model)).Append('\n');
        }

        sb.Append("name: ").Append(YamlScalarFormatter.Format(agent.Slug)).Append('\n');
        if (agent.Skills.Count > 0)
        {
            List<string> sortedSkills = [.. agent.Skills];
            sortedSkills.Sort(StringComparer.Ordinal);
            AppendYamlList(sb, "skills", sortedSkills);
        }

        AppendYamlList(sb, "tools", CompileSubagentTools(AgentProviderId.Grok, agent, toolPolicyCompiler)?.AllowedTools);

        sb.Append("---\n\n");
        string prompt = agent.SystemPrompt.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (prompt.Length > 0)
        {
            sb.Append(prompt).Append('\n');
        }

        return sb.ToString();
    }

    private static string? ResolveSubagentModel(AgentProviderId provider, ModelIntent model)
    {
        if (model.ProviderModelOverrides is not null
            && model.ProviderModelOverrides.TryGetValue(provider, out string? overrideModel)
            && !string.IsNullOrWhiteSpace(overrideModel))
        {
            return overrideModel;
        }

        if (provider == AgentProviderId.Claude)
        {
            return model.Tier switch
            {
                ModelTier.FrontierReasoning => "opus",
                ModelTier.BalancedCoding => "sonnet",
                ModelTier.FastScout => "haiku",
                _ => null,
            };
        }

        return null;
    }

    private static CompiledLaunchToolPolicy? CompileSubagentTools(
        AgentProviderId provider,
        AgentPackage agent,
        IToolPolicyCompiler toolPolicyCompiler)
    {
        if (agent.Tools.Allowed.Count == 0
            && agent.Tools.Denied.Count == 0
            && !agent.Tools.ReadOnlyWorkspace)
        {
            return null;
        }

        return toolPolicyCompiler.Compile(
            provider,
            agent.Tools,
            extraAllowedShellPrefixes: null,
            mcpServerNames: agent.McpServers);
    }

    private static void WriteStringArray(Utf8JsonWriter writer, string propertyName, IReadOnlyList<string> values)
    {
        writer.WriteStartArray(propertyName);
        foreach (string value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }

    private static void AppendYamlList(StringBuilder sb, string key, IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0)
        {
            return;
        }

        sb.Append(key).Append(":\n");
        foreach (string value in values)
        {
            sb.Append("  - ").Append(YamlScalarFormatter.Format(value)).Append('\n');
        }
    }

    private static void WriteSortedStringMap(
        Utf8JsonWriter writer,
        string propertyName,
        IReadOnlyDictionary<string, string> values)
    {
        writer.WriteStartObject(propertyName);
        foreach (KeyValuePair<string, string> kvp in ToSortedDictionary(values))
        {
            writer.WriteString(kvp.Key, kvp.Value);
        }

        writer.WriteEndObject();
    }

    private static SortedDictionary<string, string> ToSortedDictionary(IReadOnlyDictionary<string, string> source)
    {
        // Ordinal sorting guarantees byte-identical config output regardless of caller map order.
        SortedDictionary<string, string> sorted = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kvp in source)
        {
            sorted[kvp.Key] = kvp.Value;
        }

        return sorted;
    }

    private static JsonWriterOptions CreateJsonWriterOptions() => new()
    {
        Indented = true,
        NewLine = "\n",
    };

    private static byte[] AppendTrailingNewline(ReadOnlySpan<byte> jsonBytes)
    {
        byte[] result = new byte[jsonBytes.Length + 1];
        jsonBytes.CopyTo(result);
        result[^1] = (byte)'\n';
        return result;
    }

    private static string? GetSkillBinDirectoryIfPresent(string configRoot)
    {
        string skillBinDir = Path.Combine(configRoot, SkillMaterializer.SkillBinDirectoryName);
        return Directory.Exists(skillBinDir) ? skillBinDir : null;
    }

    private static void ValidateSafeFileName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (string.Equals(name, ".", StringComparison.Ordinal)
            || string.Equals(name, "..", StringComparison.Ordinal)
            || name.Contains('/', StringComparison.Ordinal)
            || name.Contains('\\', StringComparison.Ordinal)
            || name.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid agent slug '{name}'.", nameof(name));
        }
    }

    private static string EnsureSafeChildWritePath(string baseDirectory, string childName)
    {
        string fullBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        string targetPath = Path.GetFullPath(Path.Combine(fullBase, childName));
        string baseWithSeparator = string.Concat(fullBase, Path.DirectorySeparatorChar);
        StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!targetPath.StartsWith(baseWithSeparator, comparison))
        {
            throw new ArgumentException($"Resolved path escapes base directory: '{childName}'.", nameof(childName));
        }

        FileInfo fileInfo = new(targetPath);
        if (fileInfo.LinkTarget is not null
            || (fileInfo.Exists && fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new InvalidOperationException($"Refusing to write through symlink path '{targetPath}'.");
        }

        DirectoryInfo dirInfo = new(targetPath);
        if (dirInfo.LinkTarget is not null
            || (dirInfo.Exists && dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new InvalidOperationException($"Refusing to write through symlink directory '{targetPath}'.");
        }

        return targetPath;
    }
}
