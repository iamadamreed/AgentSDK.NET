using System.Buffers;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Utilities;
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
        List<string> mcpNames = new(resolvedMcpConfigs.Count + request.AdditionalMcpServerNames.Count);
        foreach (McpServerConfig server in resolvedMcpConfigs)
        {
            mcpNames.Add(server.Name);
        }

        if (request.AdditionalMcpServerNames.Count > 0)
        {
            mcpNames.AddRange(request.AdditionalMcpServerNames);
        }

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

        ToolPolicySpec effectivePolicy = request.Agent.Tools;
        if (sortedSkills.Count > 0
            && !effectivePolicy.Denied.Contains(ToolCapability.SkillInvoke)
            && !effectivePolicy.Allowed.Contains(ToolCapability.SkillInvoke))
        {
            effectivePolicy = effectivePolicy with
            {
                Allowed = [.. effectivePolicy.Allowed, ToolCapability.SkillInvoke],
            };
        }

        if ((request.Subagents.Count > 0 || request.Agent.Subagents.AllowedSubagents.Count > 0)
            && !effectivePolicy.Denied.Contains(ToolCapability.Subagent)
            && !effectivePolicy.Allowed.Contains(ToolCapability.Subagent))
        {
            effectivePolicy = effectivePolicy with
            {
                Allowed = [.. effectivePolicy.Allowed, ToolCapability.Subagent],
            };
        }

        return _toolPolicyCompiler.Compile(
            request.Provider,
            effectivePolicy,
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
                PathSafety.ValidateSafeSegment(subagent.Slug, "agent slug", nameof(subagent.Slug));
                string agentPath = PathSafety.EnsureSafeChildWritePath(agentsDir, string.Concat(subagent.Slug, ".md"));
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
                    AlwaysLoad = server.AlwaysLoad,
                });
                continue;
            }

            if (server.Credentials.Count > 0)
            {
                throw new InvalidOperationException(
                    $"MCP server '{server.Name}' declares credentials and must be routed through a gateway endpoint.");
            }

            if (ResolveDirectMcpConfig(server) is { } directConfig)
            {
                result.Add(directConfig);
            }
        }

        return result;
    }

    private static McpServerConfig? ResolveDirectMcpConfig(CanonicalMcpServer server) => server switch
    {
        StdioMcpServer stdio => new McpServerConfig
        {
            Name = stdio.Name,
            Transport = McpTransportKind.Stdio,
            Command = stdio.Command,
            Args = [.. stdio.Args],
            Env = ToSortedDictionary(stdio.Env),
            AlwaysLoad = stdio.AlwaysLoad,
        },
        StreamableHttpMcpServer http => new McpServerConfig
        {
            Name = http.Name,
            Transport = McpTransportKind.StreamableHttp,
            Endpoint = http.Endpoint,
            Headers = ToSortedDictionary(http.StaticHeaders),
            AlwaysLoad = http.AlwaysLoad,
        },
        LegacySseMcpServer sse => new McpServerConfig
        {
            Name = sse.Name,
            Transport = McpTransportKind.LegacySse,
            Endpoint = sse.SseEndpoint,
            Headers = ToSortedDictionary(sse.StaticHeaders),
            AlwaysLoad = sse.AlwaysLoad,
        },
        _ => null,
    };

    private static byte[] BuildMcpConfigJson(List<McpServerConfig> sortedServers, bool includeTypeField)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer, CreateJsonWriterOptions()))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("mcpServers"u8);

            foreach (McpServerConfig server in sortedServers)
            {
                WriteMcpServerEntry(writer, server, includeTypeField);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        AppendNewline(buffer);
        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteMcpServerEntry(Utf8JsonWriter writer, McpServerConfig server, bool includeTypeField)
    {
        writer.WriteStartObject(server.Name);

        switch (server.Transport)
        {
            case McpTransportKind.Stdio:
                if (includeTypeField)
                {
                    writer.WriteString("type"u8, "stdio"u8);
                }

                writer.WriteString("command"u8, server.Command ?? string.Empty);
                writer.WriteStartArray("args"u8);
                foreach (string arg in server.Args)
                {
                    writer.WriteStringValue(arg);
                }

                writer.WriteEndArray();
                if (server.Env.Count > 0)
                {
                    WriteSortedStringMap(writer, "env"u8, server.Env);
                }

                break;

            case McpTransportKind.StreamableHttp:
            case McpTransportKind.LegacySse:
                if (includeTypeField)
                {
                    writer.WriteString(
                        "type"u8,
                        server.Transport == McpTransportKind.StreamableHttp ? "http"u8 : "sse"u8);
                }

                writer.WriteString("url"u8, server.Endpoint?.ToString() ?? string.Empty);
                if (server.Headers.Count > 0)
                {
                    WriteSortedStringMap(writer, "headers"u8, server.Headers);
                }

                break;
        }

        if (includeTypeField && server.AlwaysLoad)
        {
            writer.WriteBoolean("alwaysLoad"u8, true);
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
            writer.WriteStartArray("skills"u8);
            for (int i = 0; i < sortedSkills.Count; i++)
            {
                SkillPackage skill = sortedSkills[i];
                writer.WriteStartObject();
                writer.WriteString("description"u8, skill.Description);
                writer.WriteString("name"u8, skill.Name);
                writer.WriteString("path"u8, stagedSkillPaths[i]);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteString("skillsDir"u8, skillsDir);
            writer.WriteEndObject();
        }

        AppendNewline(buffer);
        return buffer.WrittenSpan.ToArray();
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
                writer.WriteString("description"u8, agent.Description);

                string? model = ResolveSubagentModel(provider, agent.Model);
                if (!string.IsNullOrWhiteSpace(model))
                {
                    writer.WriteString("model"u8, model);
                }

                writer.WriteString("prompt"u8, agent.SystemPrompt);

                List<string> sortedSkills = [.. agent.Skills];
                sortedSkills.Sort(StringComparer.Ordinal);
                if (sortedSkills.Count > 0)
                {
                    WriteStringArray(writer, "skills"u8, sortedSkills);
                }

                CompiledLaunchToolPolicy? compiledTools = CompileSubagentTools(provider, agent, toolPolicyCompiler);
                if (compiledTools is not null)
                {
                    if (compiledTools.AllowedTools.Count > 0)
                    {
                        WriteStringArray(writer, "tools"u8, compiledTools.AllowedTools);
                    }

                    if (compiledTools.DisallowedTools.Count > 0)
                    {
                        WriteStringArray(writer, "disallowedTools"u8, compiledTools.DisallowedTools);
                    }
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        AppendNewline(buffer);
        return buffer.WrittenSpan.ToArray();
    }

    private static string RenderAgentMarkdown(AgentPackage agent, IToolPolicyCompiler toolPolicyCompiler)
    {
        CompiledLaunchToolPolicy? compiledTools = CompileSubagentTools(AgentProviderId.Grok, agent, toolPolicyCompiler);

        StringBuilder sb = new();
        sb.Append("---\n");
        sb.Append("description: ").Append(YamlScalarFormatter.Format(agent.Description)).Append('\n');
        AppendYamlList(sb, "disallowedTools", compiledTools?.DisallowedTools);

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

        AppendYamlList(sb, "tools", compiledTools?.AllowedTools);

        sb.Append("---\n\n");
        ReadOnlySpan<char> promptSpan = agent.SystemPrompt.AsSpan();
        if (promptSpan.Contains('\r'))
        {
            string prompt = agent.SystemPrompt.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Trim();
            if (prompt.Length > 0)
            {
                sb.Append(prompt).Append('\n');
            }
        }
        else
        {
            ReadOnlySpan<char> trimmed = promptSpan.Trim();
            if (!trimmed.IsEmpty)
            {
                sb.Append(trimmed).Append('\n');
            }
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

    private static void WriteStringArray(Utf8JsonWriter writer, ReadOnlySpan<byte> propertyName, IReadOnlyList<string> values)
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
        ReadOnlySpan<byte> propertyName,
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

    private static void AppendNewline(ArrayBufferWriter<byte> buffer)
    {
        Span<byte> dest = buffer.GetSpan(1);
        dest[0] = (byte)'\n';
        buffer.Advance(1);
    }

    private static string? GetSkillBinDirectoryIfPresent(string configRoot)
    {
        string skillBinDir = Path.Combine(configRoot, SkillMaterializer.SkillBinDirectoryName);
        return Directory.Exists(skillBinDir) ? skillBinDir : null;
    }
}
