using System.Security.Cryptography;
using System.Text;

namespace AgentSdk.Capabilities.Skills;

/// <summary>
/// Stages canonical <see cref="SkillPackage"/> bundles into an isolated per-session directory,
/// verifies declared file hashes and sizes, sets owner-only executable permissions on Unix,
/// and symlinks <c>bin/*</c> wrappers into <c>skill-bin</c>.
/// </summary>
/// <remarks>
/// All destination paths are validated to remain inside their target root and free of symlinks
/// to prevent path traversal and symlink writes. Reserved OS binary names are rejected from
/// <c>skill-bin</c>. Existing files or dangling symlinks in <c>skill-bin</c> are replaced before
/// creating each symlink.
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

    private static readonly HashSet<string> ReservedBinaryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh",
        "bash",
        "zsh",
        "git",
        "sudo",
        "ssh",
        "curl",
        "wget",
        "python",
        "python3",
        "node",
        "dotnet",
    };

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
        EnsureNoSymlink(skillDir);
        Directory.CreateDirectory(skillDir);

        string skillMarkdownPath = EnsureChildPath(skillDir, "SKILL.md");
        EnsureNoSymlink(skillMarkdownPath);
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
        Dictionary<string, SkillFileEntry> fileEntries = new(StringComparer.Ordinal);
        HashSet<string> executablePaths = new(StringComparer.Ordinal);
        foreach (SkillFileEntry entry in skill.Files)
        {
            string normalized = NormalizeRelativePath(entry.RelativePath);
            fileEntries[normalized] = entry;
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
            if (StageSingleSupportingFile(skill.Name, skillDir, kvp.Key, kvp.Value, fileEntries, executablePaths) is { } binTarget)
            {
                binTargets.Add(binTarget);
            }
        }

        return binTargets;
    }

    private static string? StageSingleSupportingFile(
        string skillName,
        string skillDir,
        string relativePath,
        ReadOnlyMemory<byte> content,
        Dictionary<string, SkillFileEntry> fileEntries,
        HashSet<string> executablePaths)
    {
        if (string.Equals(relativePath, "SKILL.md", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        byte[] bytes = content.ToArray();
        VerifyFileIntegrity(skillName, relativePath, bytes, fileEntries);

        bool isBinWrapper = relativePath.StartsWith("bin/", StringComparison.Ordinal)
            && !relativePath[4..].Contains('/', StringComparison.Ordinal);
        if (isBinWrapper)
        {
            ValidateSafeBinName(skillName, relativePath[4..]);
        }

        string targetPath = EnsureChildPath(skillDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        EnsureNoSymlinkInChain(skillDir, targetPath);

        string? parentDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        File.WriteAllBytes(targetPath, bytes);
        if (executablePaths.Contains(relativePath) || IsExecutableDirectoryPath(relativePath))
        {
            SetExecutableMode(targetPath);
        }

        return isBinWrapper ? targetPath : null;
    }

    private static void VerifyFileIntegrity(
        string skillName,
        string relativePath,
        byte[] bytes,
        Dictionary<string, SkillFileEntry> fileEntries)
    {
        if (!fileEntries.TryGetValue(relativePath, out SkillFileEntry? entry))
        {
            return;
        }

        if (entry.SizeBytes != bytes.LongLength)
        {
            throw new InvalidOperationException(
                $"Integrity check failed for '{relativePath}' in skill '{skillName}': expected size {entry.SizeBytes} bytes, got {bytes.LongLength} bytes.");
        }

        string actualSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (string.IsNullOrWhiteSpace(entry.Sha256)
            || !string.Equals(actualSha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Integrity check failed for '{relativePath}' in skill '{skillName}': SHA-256 mismatch.");
        }
    }

    private static void ValidateSafeBinName(string skillName, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)
            || string.Equals(fileName, ".", StringComparison.Ordinal)
            || string.Equals(fileName, "..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid executable name '{fileName}' in skill '{skillName}'.", nameof(fileName));
        }

        if (ReservedBinaryNames.Contains(fileName))
        {
            throw new InvalidOperationException(
                $"Skill '{skillName}' cannot stage reserved binary name '{fileName}' into '{SkillBinDirectoryName}'.");
        }
    }

    private static void CreateSkillBinSymlinks(string sessionConfigDir, List<string> binTargets)
    {
        string configRoot = Path.GetFullPath(sessionConfigDir);
        string skillBinDir = EnsureChildPath(configRoot, SkillBinDirectoryName);
        EnsureNoSymlink(skillBinDir);
        Directory.CreateDirectory(skillBinDir);

        foreach (string target in binTargets)
        {
            string fileName = Path.GetFileName(target);
            string linkPath = EnsureChildPath(skillBinDir, fileName);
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
                | UnixFileMode.UserExecute);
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
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        string combined = Path.GetFullPath(Path.Combine(fullRoot, childRelativePath));
        string rootWithSeparator = string.Concat(fullRoot, Path.DirectorySeparatorChar);
        StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!combined.StartsWith(rootWithSeparator, comparison))
        {
            throw new ArgumentException($"Resolved path escapes root directory: '{childRelativePath}'.", nameof(childRelativePath));
        }

        return combined;
    }

    private static void EnsureNoSymlinkInChain(string rootDirectory, string targetPath)
    {
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        string current = Path.GetFullPath(targetPath);
        StringComparison comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        while (!string.Equals(current, fullRoot, comparison))
        {
            EnsureNoSymlink(current);
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            current = Path.TrimEndingDirectorySeparator(parent);
        }
    }

    private static void EnsureNoSymlink(string path)
    {
        FileInfo fileInfo = new(path);
        if (fileInfo.LinkTarget is not null
            || (fileInfo.Exists && fileInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new InvalidOperationException($"Refusing to write through symlink path '{path}'.");
        }

        DirectoryInfo dirInfo = new(path);
        if (dirInfo.LinkTarget is not null
            || (dirInfo.Exists && dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new InvalidOperationException($"Refusing to write through symlink directory '{path}'.");
        }
    }
}
