using System.Buffers;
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

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> hexUtf8 = stackalloc byte[SHA256.HashSizeInBytes * 2];

        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        SHA256.HashData(skillMarkdownBytes, digest);
        WriteLowerHexUtf8(digest, hexUtf8);
        hash.AppendData("SKILL.md:"u8);
        hash.AppendData(hexUtf8);
        hash.AppendData("\n"u8);

        IReadOnlyList<SkillFileEntry> ordered = IsSortedByRelativePath(files) ? files : SortEntriesCopy(files);
        for (int i = 0; i < ordered.Count; i++)
        {
            SkillFileEntry entry = ordered[i];
            AppendUtf8(hash, entry.RelativePath);
            hash.AppendData(":"u8);
            AppendUtf8(hash, entry.Sha256);
            hash.AppendData("\n"u8);
        }

        hash.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    private static bool IsSortedByRelativePath(IReadOnlyList<SkillFileEntry> files)
    {
        for (int i = 1; i < files.Count; i++)
        {
            if (string.CompareOrdinal(files[i - 1].RelativePath, files[i].RelativePath) > 0)
            {
                return false;
            }
        }

        return true;
    }

    private static List<SkillFileEntry> SortEntriesCopy(IReadOnlyList<SkillFileEntry> files)
    {
        List<SkillFileEntry> sorted = [.. files];
        sorted.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return sorted;
    }

    private static void WriteLowerHexUtf8(ReadOnlySpan<byte> bytes, Span<byte> destination)
    {
        ReadOnlySpan<byte> hex = "0123456789abcdef"u8;
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            destination[i * 2] = hex[b >> 4];
            destination[(i * 2) + 1] = hex[b & 0x0F];
        }
    }

    private static void AppendUtf8(IncrementalHash hash, ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        byte[]? rented = maxBytes > 256 ? ArrayPool<byte>.Shared.Rent(maxBytes) : null;
        try
        {
            Span<byte> dest = rented is null ? stackalloc byte[256] : rented.AsSpan(0, maxBytes);
            int written = Encoding.UTF8.GetBytes(text, dest);
            hash.AppendData(dest[..written]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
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
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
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
            SHA256.HashData(bytes, digest);
            string sha256 = Convert.ToHexStringLower(digest);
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
}
