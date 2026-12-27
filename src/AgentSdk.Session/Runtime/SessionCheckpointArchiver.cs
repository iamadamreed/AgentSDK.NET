using System.IO.Compression;
using System.Text;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Session.Runtime;

/// <summary>
/// Portable session checkpoint archiver handling ZIP creation, safe ZipSlip-resistant extraction,
/// SQLite header validation, symlink/credential exclusions, and cross-host CWD path remapping.
/// </summary>
internal static class SessionCheckpointArchiver
{
    public static async Task<bool> TryRestoreLatestAsync(
        ISessionCheckpointStore? checkpointStore,
        SessionId sessionId,
        string configDirectory,
        string workingDirectory,
        CancellationToken ct)
    {
        if (checkpointStore is null)
        {
            return false;
        }

        SessionCheckpointManifest? manifest = await checkpointStore
            .TryGetLatestManifestAsync(sessionId, ct)
            .ConfigureAwait(false);
        if (manifest is null)
        {
            return false;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"agentsdk-rt-ckpt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string zipPath = Path.Combine(tempDir, "checkpoint.zip");
            FileStream download = new(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
            await using (download.ConfigureAwait(false))
            {
                await checkpointStore.DownloadAsync(manifest, download, ct).ConfigureAwait(false);
            }

            Directory.CreateDirectory(configDirectory);
            string targetEncodedCwd = EncodeWorkingDirectory(workingDirectory);
            await ExtractZipSafelyAsync(
                zipPath,
                Path.GetFullPath(configDirectory),
                manifest.Provider,
                manifest.SourceEncodedWorkingDirectory,
                targetEncodedCwd,
                ct).ConfigureAwait(false);
            return true;
        }
        finally
        {
            TryDeleteTempDirectory(tempDir);
        }
    }

    public static async Task ExportOnSleepAsync(
        ISessionCheckpointStore? checkpointStore,
        SessionId sessionId,
        AgentProviderId provider,
        ulong agentEpoch,
        string? vendorSessionId,
        string configDirectory,
        string workingDirectory,
        TimeProvider timeProvider,
        CancellationToken ct)
    {
        if (checkpointStore is null || !Directory.Exists(configDirectory))
        {
            return;
        }

        string fullConfigDir = Path.GetFullPath(configDirectory);
        string tempDir = Path.Combine(Path.GetTempPath(), $"agentsdk-rt-ckpt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string zipPath = Path.Combine(tempDir, "checkpoint.zip");
            string effectiveSessionId = vendorSessionId ?? sessionId.Value;
            int archivedCount = await BuildZipAsync(provider, fullConfigDir, effectiveSessionId, zipPath, ct)
                .ConfigureAwait(false);
            if (archivedCount == 0)
            {
                return;
            }

            SessionCheckpointManifest manifest = new()
            {
                SessionId = sessionId,
                Provider = provider,
                AgentEpoch = agentEpoch,
                VendorSessionId = vendorSessionId,
                SourceEncodedWorkingDirectory = EncodeWorkingDirectory(workingDirectory),
                ObjectKey = string.Empty,
                Sha256 = string.Empty,
                SizeBytes = 0,
                CreatedAtUtc = timeProvider.GetUtcNow(),
            };

            FileStream stream = new(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                await checkpointStore.SaveAsync(manifest, stream, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            TryDeleteTempDirectory(tempDir);
        }
    }

    public static async Task TryImportForResumeAsync(
        ISessionCheckpointStore? checkpointStore,
        SessionId sessionId,
        AgentProviderId provider,
        StartMode mode,
        string vendorSessionId,
        string configDirectory,
        string workingDirectory,
        CancellationToken ct)
    {
        if (mode != StartMode.Resume || checkpointStore is null)
        {
            return;
        }

        if (HasLocalCheckpointState(provider, configDirectory, vendorSessionId))
        {
            return;
        }

        await TryRestoreLatestAsync(checkpointStore, sessionId, configDirectory, workingDirectory, ct)
            .ConfigureAwait(false);
    }

    private static bool HasLocalCheckpointState(AgentProviderId provider, string configDir, string vendorSessionId)
    {
        if (!Directory.Exists(configDir))
        {
            return false;
        }

        string candidateDir = provider == AgentProviderId.Claude
            ? Path.Combine(configDir, "claude", "projects")
            : provider == AgentProviderId.Grok
                ? Path.Combine(configDir, "grok-home", "sessions")
                : Path.Combine(configDir, "home", ".gemini", "antigravity-cli", "conversations");
        if (!Directory.Exists(candidateDir))
        {
            return false;
        }

        if (provider == AgentProviderId.Antigravity && !string.IsNullOrWhiteSpace(vendorSessionId))
        {
            return File.Exists(Path.Combine(candidateDir, $"{vendorSessionId}.db"));
        }

        return Directory.EnumerateFiles(candidateDir, "*", SearchOption.AllDirectories).Any();
    }

    private static async Task<int> BuildZipAsync(
        AgentProviderId provider,
        string fullConfigDir,
        string effectiveSessionId,
        string zipPath,
        CancellationToken ct)
    {
        int count = 0;
        FileStream zipStream = new(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
        await using (zipStream.ConfigureAwait(false))
        {
            ZipArchive archive = new(zipStream, ZipArchiveMode.Create, leaveOpen: true);
            await using (archive.ConfigureAwait(false))
            {
                if (provider == AgentProviderId.Antigravity)
                {
                    string dbRel = Path.Combine("home", ".gemini", "antigravity-cli", "conversations", $"{effectiveSessionId}.db");
                    string dbFull = Path.Combine(fullConfigDir, dbRel);
                    if (File.Exists(dbFull) && !IsSymlink(dbFull) && await IsValidSqliteFileAsync(dbFull, ct).ConfigureAwait(false))
                    {
                        await AddFileAsync(archive, dbFull, dbRel.Replace('\\', '/'), ct).ConfigureAwait(false);
                        count++;
                    }

                    return count;
                }

                foreach (string filePath in Directory.EnumerateFiles(fullConfigDir, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    string relativePath = Path.GetRelativePath(fullConfigDir, filePath).Replace('\\', '/');
                    if (IsSymlink(filePath) || ShouldExclude(relativePath))
                    {
                        continue;
                    }

                    await AddFileAsync(archive, filePath, relativePath, ct).ConfigureAwait(false);
                    count++;
                }
            }
        }

        return count;
    }

    private static async Task ExtractZipSafelyAsync(
        string zipPath,
        string fullTargetDir,
        AgentProviderId provider,
        string? sourceEncodedCwd,
        string targetEncodedCwd,
        CancellationToken ct)
    {
        string targetPrefix = fullTargetDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullTargetDir
            : string.Concat(fullTargetDir, Path.DirectorySeparatorChar);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        FileStream zipStream = new(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        await using (zipStream.ConfigureAwait(false))
        {
            ZipArchive archive = new(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            await using (archive.ConfigureAwait(false))
            {
                List<(ZipArchiveEntry Entry, string Remapped)> plan = BuildRestorePlan(
                    archive,
                    fullTargetDir,
                    targetPrefix,
                    comparison,
                    provider,
                    sourceEncodedCwd,
                    targetEncodedCwd,
                    seen);

                foreach ((ZipArchiveEntry entry, string remapped) in plan)
                {
                    ct.ThrowIfCancellationRequested();
                    await WriteEntryAsync(entry, remapped, fullTargetDir, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private static List<(ZipArchiveEntry Entry, string Remapped)> BuildRestorePlan(
        ZipArchive archive,
        string fullTargetDir,
        string targetPrefix,
        StringComparison comparison,
        AgentProviderId provider,
        string? sourceEncodedCwd,
        string targetEncodedCwd,
        HashSet<string> seen)
    {
        List<(ZipArchiveEntry, string)> plan = new(archive.Entries.Count);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ValidateZipEntry(entry);
            string normalized = entry.FullName.Replace('\\', '/');
            if (ShouldExclude(normalized))
            {
                throw new InvalidDataException($"Checkpoint contains disallowed path '{entry.FullName}'.");
            }

            string remapped = RemapCwd(normalized, provider, sourceEncodedCwd, targetEncodedCwd);
            if (!seen.Add(remapped.TrimEnd('/')))
            {
                throw new InvalidOperationException($"Checkpoint contains duplicate or case-colliding path '{remapped}'.");
            }

            string resolved = Path.GetFullPath(Path.Combine(fullTargetDir, remapped.Replace('/', Path.DirectorySeparatorChar)));
            if (!resolved.StartsWith(targetPrefix, comparison) && !string.Equals(resolved, fullTargetDir, comparison))
            {
                throw new InvalidDataException($"Checkpoint entry '{entry.FullName}' escapes config directory.");
            }

            plan.Add((entry, remapped));
        }

        return plan;
    }

    private static async Task WriteEntryAsync(
        ZipArchiveEntry entry,
        string remapped,
        string fullTargetDir,
        CancellationToken ct)
    {
        string destination = Path.GetFullPath(Path.Combine(fullTargetDir, remapped.Replace('/', Path.DirectorySeparatorChar)));
        if (remapped.EndsWith('/'))
        {
            Directory.CreateDirectory(destination);
            return;
        }

        string? parent = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        Stream source = await entry.OpenAsync(ct).ConfigureAwait(false);
        await using (source.ConfigureAwait(false))
        {
            FileStream target = new(destination, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
            await using (target.ConfigureAwait(false))
            {
                await source.CopyToAsync(target, 81920, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task AddFileAsync(ZipArchive archive, string filePath, string entryName, CancellationToken ct)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
        Stream dest = await entry.OpenAsync(ct).ConfigureAwait(false);
        await using (dest.ConfigureAwait(false))
        {
            FileStream src = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 81920, useAsync: true);
            await using (src.ConfigureAwait(false))
            {
                await src.CopyToAsync(dest, 81920, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<bool> IsValidSqliteFileAsync(string dbPath, CancellationToken ct)
    {
        byte[] header = new byte[16];
        FileStream stream = new(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 64, useAsync: true);
        await using (stream.ConfigureAwait(false))
        {
            int read = await stream.ReadAsync(header, ct).ConfigureAwait(false);
            return read == 16 && header.AsSpan().SequenceEqual("SQLite format 3\0"u8);
        }
    }

    private static void ValidateZipEntry(ZipArchiveEntry entry)
    {
        string raw = entry.FullName;
        if (string.IsNullOrEmpty(raw)
            || Path.IsPathRooted(raw)
            || raw.StartsWith('/')
            || raw.StartsWith('\\')
            || (raw.Length >= 2 && char.IsAsciiLetter(raw[0]) && raw[1] == ':'))
        {
            throw new InvalidDataException($"Checkpoint entry '{raw}' uses an unsafe path.");
        }

        ReadOnlySpan<char> remaining = raw.AsSpan();
        foreach (Range range in remaining.SplitAny(['/', '\\']))
        {
            ReadOnlySpan<char> segment = remaining[range];
            if (segment.SequenceEqual(".."))
            {
                throw new InvalidDataException($"Checkpoint entry '{raw}' contains a parent-directory segment.");
            }
        }

        if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
        {
            throw new InvalidDataException($"Checkpoint entry '{raw}' is a symbolic link.");
        }
    }

    private static string RemapCwd(
        string normalizedPath,
        AgentProviderId provider,
        string? sourceEncodedCwd,
        string targetEncodedCwd)
    {
        if (string.IsNullOrWhiteSpace(sourceEncodedCwd)
            || string.Equals(sourceEncodedCwd, targetEncodedCwd, StringComparison.Ordinal))
        {
            return normalizedPath;
        }

        string? prefix = provider == AgentProviderId.Claude
            ? "claude/projects/"
            : provider == AgentProviderId.Grok
                ? "grok-home/sessions/"
                : null;
        if (prefix is null || !normalizedPath.StartsWith(prefix, StringComparison.Ordinal))
        {
            return normalizedPath;
        }

        string rest = normalizedPath[prefix.Length..];
        string srcPrefix = $"{sourceEncodedCwd}/";
        if (rest.StartsWith(srcPrefix, StringComparison.Ordinal))
        {
            return string.Concat(prefix, targetEncodedCwd, "/", rest[srcPrefix.Length..]);
        }

        return string.Equals(rest, sourceEncodedCwd, StringComparison.Ordinal)
            ? string.Concat(prefix, targetEncodedCwd)
            : normalizedPath;
    }

    private static string EncodeWorkingDirectory(string workingDirectory)
    {
        string full = Path.GetFullPath(workingDirectory);
        int end = full.Length;
        while (end > 0 && (full[end - 1] == '/' || full[end - 1] == '\\'))
        {
            end--;
        }

        bool needsReplace = false;
        for (int i = 0; i < end; i++)
        {
            char ch = full[i];
            if (ch is '/' or '\\' or ':' or '.' || char.IsWhiteSpace(ch))
            {
                needsReplace = true;
                break;
            }
        }

        if (!needsReplace)
        {
            return end == full.Length ? full : full[..end];
        }

        return string.Create(end, full, static (span, src) =>
        {
            for (int i = 0; i < span.Length; i++)
            {
                char ch = src[i];
                span[i] = ch is '/' or '\\' or ':' or '.' || char.IsWhiteSpace(ch) ? '-' : ch;
            }
        });
    }

    private static bool ShouldExclude(string relativePath)
    {
        ReadOnlySpan<char> path = relativePath.AsSpan();
        ReadOnlySpan<char> lastSegment = ReadOnlySpan<char>.Empty;
        foreach (Range range in path.SplitAny(['/', '\\']))
        {
            ReadOnlySpan<char> segment = path[range];
            if (segment.IsEmpty)
            {
                continue;
            }

            if (segment.Equals("skill-bin", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("logs", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            lastSegment = segment;
        }

        ReadOnlySpan<char> fileName = lastSegment.IsEmpty ? path : lastSegment;
        return fileName.Contains(".oauth", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith(".credentials", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("auth.json", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains(".log.", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSymlink(string path)
    {
        FileInfo info = new(path);
        return info.LinkTarget is not null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    private static void TryDeleteTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
