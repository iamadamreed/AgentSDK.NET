using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Capabilities.Utilities;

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

    private static readonly UTF8Encoding s_utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly FrozenSet<string> s_reservedBinaryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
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
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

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
        PathSafety.ValidateSafeSegment(skill.Name, "skill name", nameof(skill));

        string skillsRoot = Path.GetFullPath(targetSkillsDir);
        string skillDir = PathSafety.EnsureChildPath(skillsRoot, skill.Name);
        PathSafety.EnsureNoSymlink(skillDir);
        Directory.CreateDirectory(skillDir);

        string skillMarkdownPath = PathSafety.EnsureChildPath(skillDir, "SKILL.md");
        PathSafety.EnsureNoSymlink(skillMarkdownPath);
        string markdown = RenderSkillMarkdown(skill);
        File.WriteAllText(skillMarkdownPath, markdown, s_utf8NoBom);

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

        ReadOnlySpan<byte> bytes = content.Span;
        VerifyFileIntegrity(skillName, relativePath, bytes, fileEntries);

        bool isBinWrapper = relativePath.StartsWith("bin/", StringComparison.Ordinal)
            && !relativePath[4..].Contains('/', StringComparison.Ordinal);
        if (isBinWrapper)
        {
            ValidateSafeBinName(skillName, relativePath[4..]);
        }

        string targetPath = PathSafety.EnsureChildPath(skillDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        PathSafety.EnsureNoSymlinkInChain(skillDir, targetPath);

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
        ReadOnlySpan<byte> bytes,
        Dictionary<string, SkillFileEntry> fileEntries)
    {
        if (!fileEntries.TryGetValue(relativePath, out SkillFileEntry? entry))
        {
            return;
        }

        if (entry.SizeBytes != bytes.Length)
        {
            throw new InvalidOperationException(
                $"Integrity check failed for '{relativePath}' in skill '{skillName}': expected size {entry.SizeBytes} bytes, got {bytes.Length} bytes.");
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, hash);
        Span<char> actualHex = stackalloc char[SHA256.HashSizeInBytes * 2];
        WriteLowerHexChars(hash, actualHex);
        if (string.IsNullOrWhiteSpace(entry.Sha256)
            || !actualHex.Equals(entry.Sha256.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Integrity check failed for '{relativePath}' in skill '{skillName}': SHA-256 mismatch.");
        }
    }

    private static void WriteLowerHexChars(ReadOnlySpan<byte> bytes, Span<char> destination)
    {
        const string Hex = "0123456789abcdef";
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            destination[i * 2] = Hex[b >> 4];
            destination[(i * 2) + 1] = Hex[b & 0x0F];
        }
    }

    private static void ValidateSafeBinName(string skillName, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..")
        {
            throw new ArgumentException($"Invalid executable name '{fileName}' in skill '{skillName}'.", nameof(fileName));
        }

        if (s_reservedBinaryNames.Contains(fileName))
        {
            throw new InvalidOperationException(
                $"Skill '{skillName}' cannot stage reserved binary name '{fileName}' into '{SkillBinDirectoryName}'.");
        }
    }

    private static void CreateSkillBinSymlinks(string sessionConfigDir, List<string> binTargets)
    {
        string configRoot = Path.GetFullPath(sessionConfigDir);
        string skillBinDir = PathSafety.EnsureChildPath(configRoot, SkillBinDirectoryName);
        PathSafety.EnsureNoSymlink(skillBinDir);
        Directory.CreateDirectory(skillBinDir);

        foreach (string target in binTargets)
        {
            string fileName = Path.GetFileName(target);
            string linkPath = PathSafety.EnsureChildPath(skillBinDir, fileName);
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
        sb.Append("name: ").Append(YamlScalarFormatter.Format(skill.Name)).Append('\n');
        sb.Append("description: ").Append(YamlScalarFormatter.Format(skill.Description)).Append('\n');
        if (!string.IsNullOrWhiteSpace(skill.Version))
        {
            sb.Append("version: ").Append(YamlScalarFormatter.Format(skill.Version)).Append('\n');
        }

        sb.Append("---\n\n");

        ReadOnlySpan<char> bodySpan = skill.BodyMarkdown.AsSpan();
        if (bodySpan.Contains('\r'))
        {
            string body = skill.BodyMarkdown.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Trim();
            if (body.Length > 0)
            {
                sb.Append(body).Append('\n');
            }
        }
        else
        {
            ReadOnlySpan<char> trimmed = bodySpan.Trim();
            if (!trimmed.IsEmpty)
            {
                sb.Append(trimmed).Append('\n');
            }
        }

        return sb.ToString();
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

    private static string NormalizeRelativePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        string normalized = relativePath.Replace('\\', '/').Trim();
        if (Path.IsPathRooted(relativePath) || normalized.StartsWith('/'))
        {
            throw new ArgumentException($"Skill file path must be relative: '{relativePath}'.", nameof(relativePath));
        }

        // Reject path-traversal segments before joining with the isolated root directory.
        ReadOnlySpan<char> normalizedSpan = normalized.AsSpan();
        foreach (Range segmentRange in normalizedSpan.Split('/'))
        {
            ReadOnlySpan<char> part = normalizedSpan[segmentRange];
            if (part.IsEmpty || part is "." or "..")
            {
                throw new ArgumentException($"Invalid segment in skill file path: '{relativePath}'.", nameof(relativePath));
            }
        }

        return normalized;
    }
}
