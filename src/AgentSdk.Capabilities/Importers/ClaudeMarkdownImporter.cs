using System.Globalization;
using System.Text;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;
using VYaml.Parser;

namespace AgentSdk.Capabilities.Importers;

/// <summary>
/// Imports legacy <c>.claude/agents/*.md</c> and <c>.claude/skills/*/SKILL.md</c> Markdown files
/// into canonical, provider-agnostic packages without reflection.
/// </summary>
public static class ClaudeMarkdownImporter
{
    private const string ClaudeSkillsPrefix = ".claude/skills/";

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
        FrontmatterData frontmatter = ParseFrontmatter(markdown);
        Dictionary<string, List<string>> fields = frontmatter.Fields;

        string slug = FirstScalar(fields, "name")
            ?? fallbackSlug
            ?? throw new InvalidDataException("Agent markdown is missing a 'name' frontmatter field.");
        string displayName = FirstScalar(fields, "displayName")
            ?? FirstScalar(fields, "display-name")
            ?? slug;
        string description = FirstScalar(fields, "description") ?? string.Empty;
        string resolvedVersion = FirstScalar(fields, "version") ?? version;

        (List<ToolCapability> allowed, List<ToolCapability> denied, List<string> allowedShellPrefixes, List<string> deniedShellPatterns) =
            ParseAgentToolPolicy(frontmatter);

        ModelTier tier = ParseModelTier(FirstScalar(fields, "model"));
        string normalizedBody = RewriteClaudeSkillPaths(frontmatter.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')).Trim();

        return new AgentPackage
        {
            Slug = slug,
            Version = resolvedVersion,
            DisplayName = displayName,
            Description = description,
            SystemPrompt = normalizedBody,
            Model = new ModelIntent(tier),
            Skills = [.. SortUnique(ExpandListField(frontmatter, "skills"))],
            McpServers = [.. SortUnique(ExpandListField(frontmatter, "mcpServers").Concat(ExpandListField(frontmatter, "mcp-servers")))],
            Tools = new ToolPolicySpec
            {
                Allowed = [.. SortCapabilities(allowed)],
                Denied = [.. SortCapabilities(denied)],
                AllowedShellPrefixes = [.. SortUnique(allowedShellPrefixes)],
                DeniedShellPatterns = [.. SortUnique(deniedShellPatterns)],
            },
            RequiredToolchains = ParseToolchainSpecs(
                ExpandListField(frontmatter, "required-toolchains").Concat(ExpandListField(frontmatter, "toolchains"))),
            PlacementTags = [.. SortUnique(ExpandListField(frontmatter, "placement-tags"))],
        };
    }

    private static (List<ToolCapability> Allowed, List<ToolCapability> Denied, List<string> AllowedShellPrefixes, List<string> DeniedShellPatterns)
        ParseAgentToolPolicy(FrontmatterData frontmatter)
    {
        List<ToolCapability> allowed = [];
        List<ToolCapability> denied = [];
        List<string> allowedShellPrefixes = [];
        List<string> deniedShellPatterns = [];

        foreach (string rawTool in ExpandListField(frontmatter, "tools").Concat(ExpandListField(frontmatter, "allowed-tools")))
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

        foreach (string rawDeny in ExpandListField(frontmatter, "disallowedTools")
                     .Concat(ExpandListField(frontmatter, "disallowed-tools")))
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
        FrontmatterData frontmatter = ParseFrontmatter(markdown);
        Dictionary<string, List<string>> fields = frontmatter.Fields;

        string name = FirstScalar(fields, "name")
            ?? fallbackName
            ?? throw new InvalidDataException("Skill markdown is missing a 'name' frontmatter field.");
        string description = FirstScalar(fields, "description") ?? string.Empty;
        string resolvedVersion = FirstScalar(fields, "version") ?? version;

        List<ToolCapabilityGrant> grants = [];
        foreach (string rawEntry in ExpandListField(frontmatter, "allowed-tools")
                     .Concat(ExpandListField(frontmatter, "allowedTools")))
        {
            ToolCapabilityGrant? grant = ParseAllowedToolEntry(rawEntry);
            if (grant is not null)
            {
                grants.Add(grant);
            }
        }

        string normalizedBody = frontmatter.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        normalizedBody = RewriteClaudeSkillPaths(normalizedBody);
        (string cacheSafeBody, List<SkillStatusProbe> probes) = ExtractInlinePreprocessors(normalizedBody);

        return new SkillPackage
        {
            Name = name,
            Version = resolvedVersion,
            Description = description,
            BodyMarkdown = cacheSafeBody.Trim(),
            RequiredToolGrants = grants,
            RequiredToolchains = ParseToolchainSpecs(
                ExpandListField(frontmatter, "required-toolchains").Concat(ExpandListField(frontmatter, "toolchains"))),
            RequiredHostCapabilities = [.. SortUnique(
                ExpandListField(frontmatter, "required-host-capabilities")
                    .Concat(ExpandListField(frontmatter, "host-capabilities")))],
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

        while (index < input.Length)
        {
            int found = input.IndexOf(ClaudeSkillsPrefix, index, StringComparison.Ordinal);
            if (found < 0)
            {
                sb.Append(input, index, input.Length - index);
                break;
            }

            sb.Append(input, index, found - index);

            int nameStart = found + ClaudeSkillsPrefix.Length;
            int slashAfterName = input.IndexOf('/', nameStart);
            if (slashAfterName <= nameStart || !IsValidPathSegment(input.AsSpan(nameStart, slashAfterName - nameStart)))
            {
                sb.Append(ClaudeSkillsPrefix);
                index = nameStart;
                continue;
            }

            string skillName = input[nameStart..slashAfterName];
            int afterSkillSlash = slashAfterName + 1;

            if (input.AsSpan(afterSkillSlash).StartsWith("bin/", StringComparison.Ordinal))
            {
                int exeStart = afterSkillSlash + 4;
                int exeEnd = exeStart;
                while (exeEnd < input.Length && IsExecutableNameChar(input[exeEnd]))
                {
                    exeEnd++;
                }

                if (exeEnd > exeStart)
                {
                    sb.Append(input, exeStart, exeEnd - exeStart);
                    index = exeEnd;
                    continue;
                }
            }

            sb.Append('$')
              .Append(SkillMaterializer.SkillsDirectoryEnvironmentVariable)
              .Append('/')
              .Append(skillName)
              .Append('/');
            index = afterSkillSlash;
        }

        return sb.ToString();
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

    private static bool IsSimpleToken(string value)
    {
        if (value.Length == 0 || value.StartsWith('-'))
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
        string trimmed = rawEntry.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        int openParen = trimmed.IndexOf('(', StringComparison.Ordinal);
        if (openParen > 0 && trimmed.EndsWith(')'))
        {
            string toolName = trimmed[..openParen].Trim();
            string innerPattern = trimmed[(openParen + 1)..^1].Trim();
            ToolCapability? capability = MapToolTokenToCapability(toolName);
            if (!capability.HasValue)
            {
                return null;
            }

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
                RawDeclaration: trimmed);
        }

        ToolCapability? plainCapability = MapToolTokenToCapability(trimmed);
        return plainCapability.HasValue
            ? new ToolCapabilityGrant(plainCapability.Value, Pattern: null, RawDeclaration: trimmed)
            : null;
    }

    private static ToolCapability? MapToolTokenToCapability(string token)
    {
        string name = token.Trim();
        if (name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase))
        {
            return ToolCapability.McpAccess;
        }

        if (name.Equals("Read", StringComparison.OrdinalIgnoreCase))
        {
            return ToolCapability.FileRead;
        }

        if (name.Equals("Grep", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Glob", StringComparison.OrdinalIgnoreCase)
            || name.Equals("LS", StringComparison.OrdinalIgnoreCase))
        {
            return ToolCapability.FileSearch;
        }

        if (name.Equals("Edit", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Write", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MultiEdit", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NotebookEdit", StringComparison.OrdinalIgnoreCase))
        {
            return ToolCapability.FileWrite;
        }

        if (name.Equals("Bash", StringComparison.OrdinalIgnoreCase))
        {
            return ToolCapability.ShellExec;
        }

        if (name.Equals("WebFetch", StringComparison.OrdinalIgnoreCase))
        {
            return ToolCapability.WebFetch;
        }

        if (name.Equals("WebSearch", StringComparison.OrdinalIgnoreCase))
        {
            return ToolCapability.WebSearch;
        }

        return null;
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

    private static FrontmatterData ParseFrontmatter(string markdown)
    {
        Dictionary<string, List<string>> fields = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> preParsedListKeys = new(StringComparer.OrdinalIgnoreCase);
        string normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return new FrontmatterData(fields, preParsedListKeys, normalized);
        }

        int closingIndex = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        int bodyOffset;
        if (closingIndex >= 0)
        {
            bodyOffset = closingIndex + 5;
        }
        else if (normalized.EndsWith("\n---", StringComparison.Ordinal))
        {
            closingIndex = normalized.Length - 4;
            bodyOffset = normalized.Length;
        }
        else
        {
            return new FrontmatterData(fields, preParsedListKeys, normalized);
        }

        string header = normalized[4..closingIndex];
        string body = bodyOffset <= normalized.Length ? normalized[bodyOffset..] : string.Empty;
        ParseFrontmatterHeader(header, fields, preParsedListKeys);
        return new FrontmatterData(fields, preParsedListKeys, body);
    }

    private static void ParseFrontmatterHeader(
        string header,
        Dictionary<string, List<string>> fields,
        HashSet<string> preParsedListKeys)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return;
        }

        byte[] headerBytes = Encoding.UTF8.GetBytes(header);
        YamlParser parser = YamlParser.FromBytes(headerBytes);
        ReadTopLevelMapping(ref parser, headerBytes, fields, preParsedListKeys);
    }

    private static void ReadTopLevelMapping(
        ref YamlParser parser,
        ReadOnlySpan<byte> headerBytes,
        Dictionary<string, List<string>> fields,
        HashSet<string> preParsedListKeys)
    {
        while (!parser.End && parser.CurrentEventType is ParseEventType.Nothing or ParseEventType.StreamStart or ParseEventType.DocumentStart)
        {
            if (!parser.Read())
            {
                return;
            }
        }

        if (parser.End || parser.CurrentEventType != ParseEventType.MappingStart || !parser.Read())
        {
            return;
        }

        while (!parser.End && parser.CurrentEventType != ParseEventType.MappingEnd)
        {
            if (parser.CurrentEventType != ParseEventType.Scalar)
            {
                SkipMappingEntry(ref parser);
                continue;
            }

            string? key = parser.ReadScalarAsString();
            if (parser.End || parser.CurrentEventType == ParseEventType.MappingEnd)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                parser.SkipCurrentNode();
                continue;
            }

            ReadMappingValue(ref parser, headerBytes, key.Trim(), fields, preParsedListKeys);
        }
    }

    private static void SkipMappingEntry(ref YamlParser parser)
    {
        parser.SkipCurrentNode();
        if (!parser.End && parser.CurrentEventType != ParseEventType.MappingEnd)
        {
            parser.SkipCurrentNode();
        }
    }

    private static void ReadMappingValue(
        ref YamlParser parser,
        ReadOnlySpan<byte> headerBytes,
        string key,
        Dictionary<string, List<string>> fields,
        HashSet<string> preParsedListKeys)
    {
        switch (parser.CurrentEventType)
        {
            case ParseEventType.SequenceStart:
                fields[key] = ReadSequenceScalars(ref parser);
                preParsedListKeys.Add(key);
                break;

            case ParseEventType.Scalar:
                ReadScalarValue(ref parser, headerBytes, key, fields, preParsedListKeys);
                break;

            default:
                parser.SkipCurrentNode();
                break;
        }
    }

    private static List<string> ReadSequenceScalars(ref YamlParser parser)
    {
        List<string> items = [];
        if (!parser.Read())
        {
            return items;
        }

        while (!parser.End && parser.CurrentEventType != ParseEventType.SequenceEnd)
        {
            if (parser.CurrentEventType == ParseEventType.Scalar)
            {
                string? item = parser.IsNullScalar() ? null : parser.GetScalarAsString();
                parser.Read();
                if (!string.IsNullOrEmpty(item))
                {
                    items.Add(item);
                }
            }
            else
            {
                parser.SkipCurrentNode();
            }
        }

        if (!parser.End && parser.CurrentEventType == ParseEventType.SequenceEnd)
        {
            parser.Read();
        }

        return items;
    }

    private static void ReadScalarValue(
        ref YamlParser parser,
        ReadOnlySpan<byte> headerBytes,
        string key,
        Dictionary<string, List<string>> fields,
        HashSet<string> preParsedListKeys)
    {
        bool isNull = parser.IsNullScalar();
        bool isQuotedOrBlock = !isNull && IsQuotedOrBlockScalar(headerBytes, parser.CurrentEventStart, parser.CurrentEventEnd);
        string? value = isNull ? null : parser.GetScalarAsString();
        parser.Read();

        if (value is null)
        {
            fields[key] = [];
            preParsedListKeys.Remove(key);
            return;
        }

        fields[key] = [value];
        if (isQuotedOrBlock)
        {
            preParsedListKeys.Add(key);
        }
        else
        {
            preParsedListKeys.Remove(key);
        }
    }

    private static bool IsQuotedOrBlockScalar(ReadOnlySpan<byte> utf8, Marker start, Marker end)
    {
        int startPos = Math.Clamp(start.Position, 0, utf8.Length);
        int endPos = Math.Clamp(end.Position, startPos, utf8.Length);
        for (int i = startPos; i < endPos; i++)
        {
            byte b = utf8[i];
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                continue;
            }

            return b is (byte)'"' or (byte)'\'' or (byte)'|' or (byte)'>';
        }

        return false;
    }

    private static List<string> SplitYamlInlineList(string content)
    {
        List<string> items = [];
        StringBuilder current = new();
        char? quote = null;
        int parenDepth = 0;

        for (int i = 0; i < content.Length; i++)
        {
            char c = content[i];
            if (quote.HasValue)
            {
                if (c == '\\' && i + 1 < content.Length)
                {
                    current.Append(content[++i]);
                }
                else if (c == quote.Value)
                {
                    quote = null;
                }
                else
                {
                    current.Append(c);
                }

                continue;
            }

            if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == ',' && parenDepth == 0)
            {
                FlushTrimmedItem(items, current);
            }
            else
            {
                if (c == '(')
                {
                    parenDepth++;
                }
                else if (c == ')' && parenDepth > 0)
                {
                    parenDepth--;
                }

                current.Append(c);
            }
        }

        FlushTrimmedItem(items, current);
        return items;
    }

    private static void FlushTrimmedItem(List<string> items, StringBuilder current)
    {
        string item = current.ToString().Trim();
        if (item.Length > 0)
        {
            items.Add(item);
        }

        current.Clear();
    }

    private static string? FirstScalar(Dictionary<string, List<string>> fields, string key)
    {
        if (fields.TryGetValue(key, out List<string>? values) && values.Count > 0)
        {
            string first = values[0].Trim();
            return first.Length > 0 ? first : null;
        }

        return null;
    }

    private static IEnumerable<string> ExpandListField(FrontmatterData frontmatter, string key)
    {
        if (!frontmatter.Fields.TryGetValue(key, out List<string>? values))
        {
            yield break;
        }

        if (frontmatter.PreParsedListKeys.Contains(key))
        {
            foreach (string entry in values)
            {
                if (!string.IsNullOrWhiteSpace(entry))
                {
                    yield return entry.Trim();
                }
            }

            yield break;
        }

        foreach (string entry in values)
        {
            if (entry.Contains(',', StringComparison.Ordinal))
            {
                foreach (string part in SplitYamlInlineList(entry))
                {
                    if (part.Length > 0)
                    {
                        yield return part;
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(entry))
            {
                yield return entry.Trim();
            }
        }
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
        if (segment.IsEmpty || segment.SequenceEqual(".") || segment.SequenceEqual(".."))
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

    private readonly record struct FrontmatterData(
        Dictionary<string, List<string>> Fields,
        HashSet<string> PreParsedListKeys,
        string Body);
}
