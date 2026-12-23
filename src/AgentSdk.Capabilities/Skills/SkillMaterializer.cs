using System.Text;

namespace AgentSdk.Capabilities.Skills;

/// <summary>
/// Stages canonical <see cref="SkillPackage"/> bundles into an isolated per-session directory,
/// sets executable permissions on Unix, and symlinks <c>bin/*</c> wrappers into <c>skill-bin</c>.
/// </summary>
/// <remarks>
/// All destination paths are validated to remain inside their target root to prevent path traversal.
/// Existing files or dangling symlinks in <c>skill-bin</c> are replaced before creating each symlink.
/// </remarks>
public static class SkillMaterializer
{
    /// <summary>
    /// Environment variable name exporting the staged skills root directory to harness subprocesses.
    /// </summary>
    public const string SkillsDirectoryEnvironmentVariable = "AGENTSDK_SKILLS_DIR";

    /// <summary>
    /// Subdirectory name under the session config directory holding symlinks to skill wrapper executables.
    /// </summary>
    public const string SkillBinDirectoryName = "skill-bin";

    /// <summary>
    /// Stages a single skill under <c>&lt;targetSkillsDir&gt;/&lt;skill.Name&gt;/</c> and links any
    /// <c>bin/*</c> executables into <c>&lt;sessionConfigDir&gt;/skill-bin</c>.
    /// </summary>
    /// <param name="skill">The canonical skill package to stage.</param>
    /// <param name="targetSkillsDir">The provider-specific isolated skills root directory.</param>
    /// <param name="sessionConfigDir">The isolated session configuration root directory.</param>
    /// <returns>The full path to the staged skill directory.</returns>
    public static string Materialize(SkillPackage skill, string targetSkillsDir, string sessionConfigDir)
    {
        ArgumentNullException.ThrowIfNull(skill);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetSkillsDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionConfigDir);
        ValidateSkillName(skill.Name);

        string skillsRoot = Path.GetFullPath(targetSkillsDir);
        string skillDir = EnsureChildPath(skillsRoot, skill.Name);
        Directory.CreateDirectory(skillDir);

        string skillMarkdownPath = Path.Combine(skillDir, "SKILL.md");
        string markdown = RenderSkillMarkdown(skill);
        File.WriteAllText(skillMarkdownPath, markdown, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        List<string> binTargets = StageSupportingFiles(skill, skillDir);
        if (binTargets.Count > 0)
        {
            CreateSkillBinSymlinks(sessionConfigDir, binTargets);
        }

        return skillDir;
    }

    private static List<string> StageSupportingFiles(SkillPackage skill, string skillDir)
    {
        HashSet<string> executablePaths = new(StringComparer.Ordinal);
        foreach (SkillFileEntry entry in skill.Files)
        {
            string normalized = NormalizeRelativePath(entry.RelativePath);
            if (entry.IsExecutable || IsExecutableDirectoryPath(normalized))
            {
                executablePaths.Add(normalized);
            }
        }

        SortedDictionary<string, ReadOnlyMemory<byte>> sortedContents = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ReadOnlyMemory<byte>> kvp in skill.FileContents)
        {
            sortedContents[NormalizeRelativePath(kvp.Key)] = kvp.Value;
        }

        List<string> binTargets = [];
        foreach (KeyValuePair<string, ReadOnlyMemory<byte>> kvp in sortedContents)
        {
            string relativePath = kvp.Key;
            if (string.Equals(relativePath, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string targetPath = EnsureChildPath(skillDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            string? parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            File.WriteAllBytes(targetPath, kvp.Value.ToArray());

            if (executablePaths.Contains(relativePath) || IsExecutableDirectoryPath(relativePath))
            {
                SetExecutableMode(targetPath);
            }

            if (relativePath.StartsWith("bin/", StringComparison.Ordinal)
                && !relativePath[4..].Contains('/', StringComparison.Ordinal))
            {
                binTargets.Add(targetPath);
            }
        }

        return binTargets;
    }

    private static void CreateSkillBinSymlinks(string sessionConfigDir, List<string> binTargets)
    {
        string skillBinDir = Path.Combine(Path.GetFullPath(sessionConfigDir), SkillBinDirectoryName);
        Directory.CreateDirectory(skillBinDir);

        foreach (string target in binTargets)
        {
            string linkPath = Path.Combine(skillBinDir, Path.GetFileName(target));
            // Check LinkTarget too so broken symlinks (where File.Exists is false) are replaced cleanly.
            FileInfo linkInfo = new(linkPath);
            if (File.Exists(linkPath) || Directory.Exists(linkPath) || linkInfo.LinkTarget is not null)
            {
                File.Delete(linkPath);
            }

            File.CreateSymbolicLink(linkPath, target);
        }
    }

    /// <summary>
    /// Renders a deterministic, LF-normalized <c>SKILL.md</c> file for the supplied skill package.
    /// </summary>
    /// <param name="skill">The skill package to render.</param>
    /// <returns>The rendered Markdown text with YAML frontmatter.</returns>
    public static string RenderSkillMarkdown(SkillPackage skill)
    {
        ArgumentNullException.ThrowIfNull(skill);

        StringBuilder sb = new();
        sb.Append("---\n");
        sb.Append("name: ").Append(FormatYamlScalar(skill.Name)).Append('\n');
        sb.Append("description: ").Append(FormatYamlScalar(skill.Description)).Append('\n');
        if (!string.IsNullOrWhiteSpace(skill.Version))
        {
            sb.Append("version: ").Append(FormatYamlScalar(skill.Version)).Append('\n');
        }

        sb.Append("---\n\n");

        string body = skill.BodyMarkdown.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (body.Length > 0)
        {
            sb.Append(body).Append('\n');
        }

        return sb.ToString();
    }

    private static string FormatYamlScalar(string value)
    {
        string singleLine = value.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Trim();
        string escaped = singleLine.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return string.Concat("\"", escaped, "\"");
    }

    private static bool IsExecutableDirectoryPath(string normalizedRelativePath)
        => normalizedRelativePath.StartsWith("bin/", StringComparison.Ordinal)
           || normalizedRelativePath.StartsWith("scripts/", StringComparison.Ordinal);

    private static void SetExecutableMode(string filePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                filePath,
                UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead
                | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead
                | UnixFileMode.OtherExecute);
        }
    }

    private static void ValidateSkillName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains('/', StringComparison.Ordinal)
            || name.Contains('\\', StringComparison.Ordinal)
            || string.Equals(name, ".", StringComparison.Ordinal)
            || string.Equals(name, "..", StringComparison.Ordinal)
            || name.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid skill name '{name}'.", nameof(name));
        }
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        string normalized = relativePath.Replace('\\', '/').Trim();
        if (Path.IsPathRooted(relativePath) || normalized.StartsWith('/'))
        {
            throw new ArgumentException($"Skill file path must be relative: '{relativePath}'.", nameof(relativePath));
        }

        // Reject path-traversal segments before joining with the isolated root directory.
        string[] parts = normalized.Split('/');
        foreach (string part in parts)
        {
            if (part.Length == 0 || string.Equals(part, ".", StringComparison.Ordinal) || string.Equals(part, "..", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Invalid segment in skill file path: '{relativePath}'.", nameof(relativePath));
            }
        }

        return normalized;
    }

    private static string EnsureChildPath(string rootDirectory, string childRelativePath)
    {
        string fullRoot = Path.GetFullPath(rootDirectory);
        string combined = Path.GetFullPath(Path.Combine(fullRoot, childRelativePath));
        string rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : string.Concat(fullRoot, Path.DirectorySeparatorChar);

        if (!combined.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Resolved path escapes root directory: '{childRelativePath}'.", nameof(childRelativePath));
        }

        return combined;
    }
}
