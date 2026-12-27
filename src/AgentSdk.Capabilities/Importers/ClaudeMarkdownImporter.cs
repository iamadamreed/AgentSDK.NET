using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Capabilities.Importers;

/// <summary>
/// Imports legacy <c>.claude/agents/*.md</c> and <c>.claude/skills/*/SKILL.md</c> Markdown files
/// into canonical, provider-agnostic packages without reflection.
/// </summary>
public static class ClaudeMarkdownImporter
{
    private const string ClaudeSkillsPrefix = ".claude/skills/";

    private static readonly FrozenDictionary<string, ToolCapability> s_toolCapabilities =
        new Dictionary<string, ToolCapability>(StringComparer.OrdinalIgnoreCase)
        {
            ["Read"] = ToolCapability.FileRead,
            ["Grep"] = ToolCapability.FileSearch,
            ["Glob"] = ToolCapability.FileSearch,
            ["LS"] = ToolCapability.FileSearch,
            ["Edit"] = ToolCapability.FileWrite,
            ["Write"] = ToolCapability.FileWrite,
            ["MultiEdit"] = ToolCapability.FileWrite,
            ["NotebookEdit"] = ToolCapability.FileWrite,
            ["Bash"] = ToolCapability.ShellExec,
            ["WebFetch"] = ToolCapability.WebFetch,
            ["WebSearch"] = ToolCapability.WebSearch,
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, ToolCapability>.AlternateLookup<ReadOnlySpan<char>> s_toolCapabilitiesLookup =
        s_toolCapabilities.GetAlternateLookup<ReadOnlySpan<char>>();

    /// <summary>
    /// Parses a Claude agent Markdown document (<c>.claude/agents/*.md</c>) into an <see cref="AgentPackage"/>.
    /// </summary>
    /// <param name="markdown">The raw Markdown document content.</param>
    /// <param name="fallbackSlug">Fallback slug when frontmatter omits <c>name</c>.</param>
    /// <param name="version">Version tag assigned to the imported package.</param>
    /// <returns>The imported canonical agent package.</returns>
    public static AgentPackage ImportAgentMarkdown(
        string markdown,
        string? fallbackSlug = null,
        string version = "1.0.0")
    {
        ArgumentNullException.ThrowIfNull(markdown);
        YamlFrontmatterParser.FrontmatterData frontmatter = YamlFrontmatterParser.Parse(markdown);
        Dictionary<string, List<string>> fields = frontmatter.Fields;

        string slug = YamlFrontmatterParser.FirstScalar(fields, "name")
            ?? fallbackSlug
            ?? throw new InvalidDataException("Agent markdown is missing a 'name' frontmatter field.");
        string displayName = YamlFrontmatterParser.FirstScalar(fields, "displayName")
            ?? YamlFrontmatterParser.FirstScalar(fields, "display-name")
            ?? slug;
        string description = YamlFrontmatterParser.FirstScalar(fields, "description") ?? string.Empty;
        string resolvedVersion = YamlFrontmatterParser.FirstScalar(fields, "version") ?? version;

        (List<ToolCapability> allowed, List<ToolCapability> denied, List<string> allowedShellPrefixes, List<string> deniedShellPatterns) =
            ParseAgentToolPolicy(frontmatter);

        ModelTier tier = ParseModelTier(YamlFrontmatterParser.FirstScalar(fields, "model"));
        // frontmatter.Body is already LF-normalized by YamlFrontmatterParser.Parse.
        string normalizedBody = RewriteClaudeSkillPaths(frontmatter.Body).Trim();

        return new AgentPackage
        {
            Slug = slug,
            Version = resolvedVersion,
            DisplayName = displayName,
            Description = description,
            SystemPrompt = normalizedBody,
            Model = new ModelIntent(tier),
            Skills = [.. SortUnique(YamlFrontmatterParser.ExpandListField(frontmatter, "skills"))],
            McpServers = [.. SortUnique(YamlFrontmatterParser.ExpandListField(frontmatter, "mcpServers").Concat(YamlFrontmatterParser.ExpandListField(frontmatter, "mcp-servers")))],
            Tools = new ToolPolicySpec
            {
                Allowed = [.. SortCapabilities(allowed)],
                Denied = [.. SortCapabilities(denied)],
                AllowedShellPrefixes = [.. SortUnique(allowedShellPrefixes)],
                DeniedShellPatterns = [.. SortUnique(deniedShellPatterns)],
            },
            RequiredToolchains = ParseToolchainSpecs(
                YamlFrontmatterParser.ExpandListField(frontmatter, "required-toolchains").Concat(YamlFrontmatterParser.ExpandListField(frontmatter, "toolchains"))),
            PlacementTags = [.. SortUnique(YamlFrontmatterParser.ExpandListField(frontmatter, "placement-tags"))],
        };
    }

    private static (List<ToolCapability> Allowed, List<ToolCapability> Denied, List<string> AllowedShellPrefixes, List<string> DeniedShellPatterns)
        ParseAgentToolPolicy(YamlFrontmatterParser.FrontmatterData frontmatter)
    {
        List<ToolCapability> allowed = [];
        List<ToolCapability> denied = [];
        List<string> allowedShellPrefixes = [];
        List<string> deniedShellPatterns = [];

        foreach (string rawTool in YamlFrontmatterParser.ExpandListField(frontmatter, "tools").Concat(YamlFrontmatterParser.ExpandListField(frontmatter, "allowed-tools")))
        {
            ToolCapabilityGrant? grant = ParseAllowedToolEntry(rawTool);
            if (grant is null)
            {
                continue;
            }

            if (!allowed.Contains(grant.Capability))
            {
                allowed.Add(grant.Capability);
            }

            if (grant.Capability == ToolCapability.ShellExec && !string.IsNullOrWhiteSpace(grant.Pattern))
            {
                allowedShellPrefixes.Add(grant.Pattern);
            }
        }

        foreach (string rawDeny in YamlFrontmatterParser.ExpandListField(frontmatter, "disallowedTools")
                     .Concat(YamlFrontmatterParser.ExpandListField(frontmatter, "disallowed-tools")))
        {
            ToolCapabilityGrant? grant = ParseAllowedToolEntry(rawDeny);
            if (grant is null)
            {
                continue;
            }

            if (grant.Capability == ToolCapability.ShellExec && !string.IsNullOrWhiteSpace(grant.Pattern))
            {
                deniedShellPatterns.Add(grant.Pattern);
            }
            else if (!denied.Contains(grant.Capability))
            {
                denied.Add(grant.Capability);
            }
        }

        return (allowed, denied, allowedShellPrefixes, deniedShellPatterns);
    }

    /// <summary>
    /// Reads and parses a Claude agent Markdown file from disk.
    /// </summary>
    /// <param name="filePath">Path to the <c>*.md</c> file.</param>
    /// <param name="version">Version tag assigned to the imported package.</param>
    /// <returns>The imported canonical agent package.</returns>
    public static AgentPackage ImportAgentFile(string filePath, string version = "1.0.0")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string markdown = File.ReadAllText(filePath, Encoding.UTF8);
        string fallbackSlug = Path.GetFileNameWithoutExtension(filePath);
        return ImportAgentMarkdown(markdown, fallbackSlug, version);
    }

    /// <summary>
    /// Parses a Claude skill Markdown document (<c>SKILL.md</c>) into a canonical <see cref="SkillPackage"/>.
    /// Rewrites <c>.claude/skills/</c> paths, parses <c>allowed-tools</c> into canonical grants,
    /// and converts inline <c>!`cmd`</c> preprocessors into declarative <see cref="SkillStatusProbe"/> entries.
    /// </summary>
    /// <param name="markdown">The raw <c>SKILL.md</c> content.</param>
    /// <param name="fallbackName">Fallback skill name when frontmatter omits <c>name</c>.</param>
    /// <param name="version">Version tag assigned when frontmatter omits <c>version</c>.</param>
    /// <param name="fileContents">Optional bundled file bytes keyed by normalized relative path.</param>
    /// <param name="files">Optional bundled file metadata entries.</param>
    /// <param name="bundleSha256">Optional precomputed lowercase hex SHA-256 digest of the bundle.</param>
    /// <returns>The imported canonical skill package.</returns>
    public static SkillPackage ImportSkillMarkdown(
        string markdown,
        string? fallbackName = null,
        string version = "1.0.0",
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? fileContents = null,
        IReadOnlyList<SkillFileEntry>? files = null,
        string? bundleSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        YamlFrontmatterParser.FrontmatterData frontmatter = YamlFrontmatterParser.Parse(markdown);
        Dictionary<string, List<string>> fields = frontmatter.Fields;

        string name = YamlFrontmatterParser.FirstScalar(fields, "name")
            ?? fallbackName
            ?? throw new InvalidDataException("Skill markdown is missing a 'name' frontmatter field.");
        string description = YamlFrontmatterParser.FirstScalar(fields, "description") ?? string.Empty;
        string resolvedVersion = YamlFrontmatterParser.FirstScalar(fields, "version") ?? version;

        List<ToolCapabilityGrant> grants = [];
        foreach (string rawEntry in YamlFrontmatterParser.ExpandListField(frontmatter, "allowed-tools")
                     .Concat(YamlFrontmatterParser.ExpandListField(frontmatter, "allowedTools")))
        {
            ToolCapabilityGrant? grant = ParseAllowedToolEntry(rawEntry);
            if (grant is not null)
            {
                grants.Add(grant);
            }
        }

        // frontmatter.Body is already LF-normalized by YamlFrontmatterParser.Parse.
        string normalizedBody = RewriteClaudeSkillPaths(frontmatter.Body);
        (string cacheSafeBody, List<SkillStatusProbe> probes) = ExtractInlinePreprocessors(normalizedBody);

        return new SkillPackage
        {
            Name = name,
            Version = resolvedVersion,
            Description = description,
            BodyMarkdown = cacheSafeBody.Trim(),
            RequiredToolGrants = grants,
            RequiredToolchains = ParseToolchainSpecs(
                YamlFrontmatterParser.ExpandListField(frontmatter, "required-toolchains").Concat(YamlFrontmatterParser.ExpandListField(frontmatter, "toolchains"))),
            RequiredHostCapabilities = [.. SortUnique(
                YamlFrontmatterParser.ExpandListField(frontmatter, "required-host-capabilities")
                    .Concat(YamlFrontmatterParser.ExpandListField(frontmatter, "host-capabilities")))],
            StatusProbes = probes,
            Files = files ?? [],
            FileContents = fileContents ?? new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal),
            BundleSha256 = bundleSha256,
        };
    }

    /// <summary>
    /// Loads and imports a skill directory containing <c>SKILL.md</c> and optional supporting subdirectories.
    /// </summary>
    /// <param name="skillDirectory">Path to the skill directory.</param>
    /// <param name="version">Fallback version tag when frontmatter omits <c>version</c>.</param>
    /// <returns>The imported canonical skill package with file entries, contents, and SHA-256 hash.</returns>
    public static SkillPackage ImportSkillDirectory(string skillDirectory, string version = "1.0.0")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(skillDirectory);
        return AgentSkillsDirectoryLoader.LoadSkill(skillDirectory, version);
    }

    /// <summary>
    /// Rewrites hardcoded <c>.claude/skills/&lt;name&gt;/bin/&lt;exe&gt;</c> references to <c>&lt;exe&gt;</c>
    /// and <c>.claude/skills/&lt;name&gt;/</c> references to <c>$AGENTSDK_SKILLS_DIR/&lt;name&gt;/</c>.
    /// </summary>
    /// <param name="input">The text containing potential Claude skill paths.</param>
    /// <returns>The rewritten portable text.</returns>
    public static string RewriteClaudeSkillPaths(string input)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains(ClaudeSkillsPrefix, StringComparison.Ordinal))
        {
            return input;
        }

        StringBuilder sb = new(input.Length);
        int index = 0;

        ReadOnlySpan<char> inputSpan = input.AsSpan();
        while (index < inputSpan.Length)
        {
            int relFound = inputSpan[index..].IndexOf(ClaudeSkillsPrefix, StringComparison.Ordinal);
            if (relFound < 0)
            {
                sb.Append(inputSpan[index..]);
                break;
            }

            int found = index + relFound;
            sb.Append(inputSpan.Slice(index, found - index));
            index = AppendRewrittenSkillPath(sb, inputSpan, found + ClaudeSkillsPrefix.Length);
        }

        return sb.ToString();
    }

    private static int AppendRewrittenSkillPath(StringBuilder sb, ReadOnlySpan<char> inputSpan, int nameStart)
    {
        int relSlash = inputSpan[nameStart..].IndexOf('/');
        int slashAfterName = relSlash >= 0 ? nameStart + relSlash : -1;
        if (slashAfterName <= nameStart || !IsValidPathSegment(inputSpan.Slice(nameStart, slashAfterName - nameStart)))
        {
            sb.Append(ClaudeSkillsPrefix);
            return nameStart;
        }

        ReadOnlySpan<char> skillName = inputSpan.Slice(nameStart, slashAfterName - nameStart);
        int afterSkillSlash = slashAfterName + 1;
        if (inputSpan[afterSkillSlash..].StartsWith("bin/", StringComparison.Ordinal))
        {
            int exeStart = afterSkillSlash + 4;
            int exeEnd = exeStart;
            while (exeEnd < inputSpan.Length && IsExecutableNameChar(inputSpan[exeEnd]))
            {
                exeEnd++;
            }

            if (exeEnd > exeStart)
            {
                sb.Append(inputSpan.Slice(exeStart, exeEnd - exeStart));
                return exeEnd;
            }
        }

        sb.Append('$')
          .Append(SkillMaterializer.SkillsDirectoryEnvironmentVariable)
          .Append('/')
          .Append(skillName)
          .Append('/');
        return afterSkillSlash;
    }

    private static (string Body, List<SkillStatusProbe> Probes) ExtractInlinePreprocessors(string input)
    {
        List<SkillStatusProbe> probes = [];
        if (!input.Contains("!`", StringComparison.Ordinal))
        {
            return (input, probes);
        }

        StringBuilder sb = new(input.Length);
        int index = 0;

        while (index < input.Length)
        {
            int marker = input.IndexOf("!`", index, StringComparison.Ordinal);
            if (marker < 0)
            {
                sb.Append(input, index, input.Length - index);
                break;
            }

            sb.Append(input, index, marker - index);

            int cmdStart = marker + 2;
            int cmdEnd = input.IndexOf('`', cmdStart);
            if (cmdEnd < 0)
            {
                sb.Append(input, marker, input.Length - marker);
                break;
            }

            string rawCommand = input[cmdStart..cmdEnd].Trim();
            string rewrittenCommand = RewriteClaudeSkillPaths(rawCommand);
            List<string> argv = SplitCommandLine(rewrittenCommand);

            if (argv.Count > 0)
            {
                string executable = argv[0];
                string[] args = argv.Count > 1 ? [.. argv.Skip(1)] : [];
                string probeName = BuildProbeName(executable, args, probes.Count + 1);
                probes.Add(new SkillStatusProbe(probeName, executable, args));
                sb.Append("Run `").Append(rewrittenCommand).Append("` to check current status.");
            }
            else
            {
                sb.Append(rewrittenCommand);
            }

            index = cmdEnd + 1;
        }

        return (sb.ToString(), probes);
    }

    private static string BuildProbeName(string executable, string[] args, int ordinal)
    {
        string baseName = Path.GetFileName(executable);
        string candidate = args.Length > 0 && IsSimpleToken(args[0])
            ? string.Concat(baseName, "-", args[0])
            : baseName;

        StringBuilder sanitized = new(candidate.Length);
        foreach (char c in candidate)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '-')
            {
                sanitized.Append(char.ToLowerInvariant(c));
            }
            else if (c is '_' or ' ' or '.')
            {
                sanitized.Append('-');
            }
        }

        string result = sanitized.ToString().Trim('-');
        return result.Length > 0
            ? result
            : string.Create(CultureInfo.InvariantCulture, $"probe-{ordinal}");
    }

    private static bool IsSimpleToken(ReadOnlySpan<char> value)
    {
        if (value.IsEmpty || value.StartsWith('-'))
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static ToolCapabilityGrant? ParseAllowedToolEntry(string rawEntry)
    {
        ReadOnlySpan<char> trimmed = rawEntry.AsSpan().Trim();
        if (trimmed.IsEmpty)
        {
            return null;
        }

        int openParen = trimmed.IndexOf('(');
        if (openParen > 0 && trimmed.EndsWith(')'))
        {
            ReadOnlySpan<char> toolName = trimmed[..openParen].Trim();
            ToolCapability? capability = MapToolTokenToCapability(toolName);
            if (!capability.HasValue)
            {
                return null;
            }

            string innerPattern = trimmed[(openParen + 1)..^1].Trim().ToString();
            string normalizedPattern = RewriteClaudeSkillPaths(innerPattern);
            if (normalizedPattern.EndsWith(":*", StringComparison.Ordinal))
            {
                normalizedPattern = normalizedPattern[..^2].TrimEnd();
            }
            else if (normalizedPattern.EndsWith('*'))
            {
                normalizedPattern = normalizedPattern[..^1].TrimEnd();
            }

            return new ToolCapabilityGrant(
                Capability: capability.Value,
                Pattern: normalizedPattern.Length > 0 ? normalizedPattern : null,
                RawDeclaration: trimmed.ToString());
        }

        ToolCapability? plainCapability = MapToolTokenToCapability(trimmed);
        return plainCapability.HasValue
            ? new ToolCapabilityGrant(plainCapability.Value, Pattern: null, RawDeclaration: trimmed.ToString())
            : null;
    }

    private static ToolCapability? MapToolTokenToCapability(ReadOnlySpan<char> token)
    {
        ReadOnlySpan<char> name = token.Trim();
        if (name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            return ToolCapability.McpAccess;
        }

        return s_toolCapabilitiesLookup.TryGetValue(name, out ToolCapability capability)
            ? capability
            : null;
    }

    private static ModelTier ParseModelTier(string? rawModel)
    {
        if (string.IsNullOrWhiteSpace(rawModel))
        {
            return ModelTier.BalancedCoding;
        }

        if (rawModel.Contains("opus", StringComparison.OrdinalIgnoreCase)
            || rawModel.Contains("frontier", StringComparison.OrdinalIgnoreCase)
            || rawModel.Contains("reasoning", StringComparison.OrdinalIgnoreCase))
        {
            return ModelTier.FrontierReasoning;
        }

        if (rawModel.Contains("haiku", StringComparison.OrdinalIgnoreCase)
            || rawModel.Contains("mini", StringComparison.OrdinalIgnoreCase)
            || rawModel.Contains("fast", StringComparison.OrdinalIgnoreCase)
            || rawModel.Contains("scout", StringComparison.OrdinalIgnoreCase))
        {
            return ModelTier.FastScout;
        }

        return ModelTier.BalancedCoding;
    }

    private static List<ToolchainSpec> ParseToolchainSpecs(IEnumerable<string> rawSpecs)
    {
        List<ToolchainSpec> specs = [];
        foreach (string raw in rawSpecs)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            int opIndex = -1;
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (trimmed[i] is '>' or '<' or '=' or '^' or '~')
                {
                    opIndex = i;
                    break;
                }
            }

            if (opIndex > 0)
            {
                string name = trimmed[..opIndex].Trim();
                string range = trimmed[opIndex..].Trim();
                specs.Add(new ToolchainSpec(name, range.Length > 0 ? range : null));
            }
            else
            {
                specs.Add(new ToolchainSpec(trimmed));
            }
        }

        specs.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return specs;
    }

    private static List<string> SplitCommandLine(string command)
    {
        List<string> tokens = [];
        StringBuilder current = new();
        char? quote = null;

        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (quote.HasValue)
            {
                if (c == '\\' && quote.Value == '"' && i + 1 < command.Length)
                {
                    current.Append(command[i + 1]);
                    i++;
                    continue;
                }

                if (c == quote.Value)
                {
                    quote = null;
                    continue;
                }

                current.Append(c);
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static bool IsValidPathSegment(ReadOnlySpan<char> segment)
    {
        if (segment.IsEmpty || segment is "." or "..")
        {
            return false;
        }

        foreach (char c in segment)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsExecutableNameChar(char c)
        => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.';

    private static List<string> SortUnique(IEnumerable<string> values)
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

    private static List<ToolCapability> SortCapabilities(IEnumerable<ToolCapability> capabilities)
    {
        List<ToolCapability> list = [.. capabilities];
        list.Sort();
        return list;
    }
}
