using System.Security.Cryptography;
using System.Text;
using AgentSdk.Capabilities.Skills;

namespace AgentSdk.Capabilities.Importers;

/// <summary>
/// Loads canonical <see cref="SkillPackage"/> definitions from <c>agentskills.io</c> directory trees,
/// skipping <c>evals/</c> and hidden directories while computing deterministic lowercase hex SHA-256 hashes.
/// </summary>
public static class AgentSkillsDirectoryLoader
{
    /// <summary>
    /// Recursively discovers and loads all skills under <paramref name="rootDirectory"/>,
    /// returning them sorted lexicographically by <see cref="SkillPackage.Name"/>.
    /// </summary>
    /// <param name="rootDirectory">Root directory containing skill directories or category subdirectories.</param>
    /// <returns>The loaded skills sorted lexicographically by name.</returns>
    public static IReadOnlyList<SkillPackage> LoadDirectory(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);

        string fullRoot = Path.GetFullPath(rootDirectory);
        if (!Directory.Exists(fullRoot))
        {
            return [];
        }

        List<SkillPackage> skills = [];
        WalkForSkills(fullRoot, skills);
        skills.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return skills;
    }

    /// <summary>
    /// Loads a single skill directory containing <c>SKILL.md</c> and optional supporting files.
    /// </summary>
    /// <param name="skillDirectory">Path to the skill directory.</param>
    /// <param name="defaultVersion">Fallback version when frontmatter omits <c>version</c>.</param>
    /// <returns>The loaded skill package with SHA-256 digests and file contents.</returns>
    public static SkillPackage LoadSkill(string skillDirectory, string defaultVersion = "1.0.0")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(skillDirectory);

        string fullDir = Path.GetFullPath(skillDirectory);
        string skillMarkdownPath = Path.Combine(fullDir, "SKILL.md");
        if (!File.Exists(skillMarkdownPath))
        {
            throw new FileNotFoundException($"Skill entrypoint not found: '{skillMarkdownPath}'.", skillMarkdownPath);
        }

        byte[] skillMdBytes = File.ReadAllBytes(skillMarkdownPath);
        string skillMdText = Encoding.UTF8.GetString(skillMdBytes);
        string fallbackName = Path.GetFileName(fullDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        List<SkillFileEntry> entries = [];
        Dictionary<string, ReadOnlyMemory<byte>> contents = new(StringComparer.Ordinal);
        CollectSkillFiles(fullDir, fullDir, entries, contents);

        entries.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        string bundleSha256 = ComputeBundleSha256(skillMdBytes, entries);

        return ClaudeMarkdownImporter.ImportSkillMarkdown(
            markdown: skillMdText,
            fallbackName: fallbackName,
            version: defaultVersion,
            fileContents: contents,
            files: entries,
            bundleSha256: bundleSha256);
    }

    /// <summary>
    /// Computes a deterministic lowercase hex SHA-256 digest over <c>SKILL.md</c> bytes and sorted file entries.
    /// </summary>
    /// <param name="skillMarkdownBytes">The UTF-8 bytes of <c>SKILL.md</c>.</param>
    /// <param name="files">The bundled file metadata entries.</param>
    /// <returns>A lowercase hexadecimal SHA-256 digest string.</returns>
    public static string ComputeBundleSha256(ReadOnlySpan<byte> skillMarkdownBytes, IReadOnlyList<SkillFileEntry> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string mdSha = Convert.ToHexStringLower(SHA256.HashData(skillMarkdownBytes));
        AppendLine(hash, string.Concat("SKILL.md:", mdSha));

        List<SkillFileEntry> sorted = [.. files];
        sorted.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        foreach (SkillFileEntry entry in sorted)
        {
            AppendLine(hash, string.Concat(entry.RelativePath, ":", entry.Sha256));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void WalkForSkills(string currentDirectory, List<SkillPackage> skills)
    {
        string skillFile = Path.Combine(currentDirectory, "SKILL.md");
        if (File.Exists(skillFile))
        {
            skills.Add(LoadSkill(currentDirectory));
            return;
        }

        string[] subdirs = Directory.GetDirectories(currentDirectory);
        Array.Sort(subdirs, StringComparer.Ordinal);
        foreach (string subdir in subdirs)
        {
            string name = Path.GetFileName(subdir);
            if (ShouldSkipDirectory(name))
            {
                continue;
            }

            WalkForSkills(subdir, skills);
        }
    }

    private static void CollectSkillFiles(
        string skillRoot,
        string currentDirectory,
        List<SkillFileEntry> entries,
        Dictionary<string, ReadOnlyMemory<byte>> contents)
    {
        string[] files = Directory.GetFiles(currentDirectory);
        Array.Sort(files, StringComparer.Ordinal);
        foreach (string file in files)
        {
            string fileName = Path.GetFileName(file);
            if (fileName.StartsWith('.'))
            {
                continue;
            }

            string relativePath = Path.GetRelativePath(skillRoot, file).Replace('\\', '/');
            if (string.Equals(relativePath, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            byte[] bytes = File.ReadAllBytes(file);
            string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            bool isExecutable = IsExecutable(relativePath, file);

            entries.Add(new SkillFileEntry(relativePath, isExecutable, sha256, bytes.LongLength));
            contents[relativePath] = bytes;
        }

        string[] subdirs = Directory.GetDirectories(currentDirectory);
        Array.Sort(subdirs, StringComparer.Ordinal);
        foreach (string subdir in subdirs)
        {
            string name = Path.GetFileName(subdir);
            if (ShouldSkipDirectory(name))
            {
                continue;
            }

            CollectSkillFiles(skillRoot, subdir, entries, contents);
        }
    }

    private static bool ShouldSkipDirectory(string directoryName)
        => string.IsNullOrEmpty(directoryName)
           || directoryName.StartsWith('.')
           || string.Equals(directoryName, "evals", StringComparison.OrdinalIgnoreCase);

    private static bool IsExecutable(string normalizedRelativePath, string fullPath)
    {
        if (normalizedRelativePath.StartsWith("bin/", StringComparison.Ordinal)
            || normalizedRelativePath.StartsWith("scripts/", StringComparison.Ordinal))
        {
            return true;
        }

        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(fullPath);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != UnixFileMode.None;
        }

        return false;
    }

    private static void AppendLine(IncrementalHash hash, string line)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(line));
        hash.AppendData("\n"u8);
    }
}
