using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Git;
using AgentSdk.Nats.Fabric;

namespace AgentSdk.Nats.Storage;

/// <summary>
/// Transfers isolated Git workspaces across hosts through <see cref="NatsArtifactStore"/> using
/// verified incremental Git bundles, binary tracked patches, and capped symlink-free untracked zip archives.
/// </summary>
public sealed class NatsWorkspaceSynchronizer : IWorkspaceSynchronizer
{
    /// <summary>Default maximum compressed size for <c>untracked.zip</c> (50 MiB).</summary>
    public const long DefaultMaxUntrackedArchiveBytes = 50L * 1024L * 1024L;

    /// <summary>Default maximum cumulative extracted size for <c>untracked.zip</c> (100 MiB).</summary>
    public const long DefaultMaxUntrackedExtractedBytes = 100L * 1024L * 1024L;

    /// <summary>Default maximum number of entries permitted in <c>untracked.zip</c>.</summary>
    public const int DefaultMaxUntrackedEntryCount = 10_000;

    private const int Sha256HexLength = 64;
    private const int UnixFileTypeMask = 0xF000;
    private const int UnixSymlinkFileType = 0xA000;
    private const long DefaultMaxBundleOrPatchBytes = 512L * 1024L * 1024L;
    private static readonly SearchValues<char> PathSeparators = SearchValues.Create(['/', '\\']);

    private readonly NatsArtifactStore _artifactStore;
    private readonly SafeGitWorkspaceCloner _gitCloner;
    private readonly TimeProvider _timeProvider;
    private readonly long _maxUntrackedArchiveBytes;
    private readonly long _maxUntrackedExtractedBytes;
    private readonly int _maxUntrackedEntryCount;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsWorkspaceSynchronizer"/>.
    /// </summary>
    /// <param name="artifactStore">Streaming NATS Object Store-backed artifact store.</param>
    /// <param name="gitCloner">Hardened Git command runner keeping <c>protocol.file.allow=never</c>.</param>
    /// <param name="timeProvider">Optional time provider for manifest timestamps.</param>
    /// <param name="maxUntrackedArchiveBytes">Maximum compressed byte size allowed for <c>untracked.zip</c>.</param>
    /// <param name="maxUntrackedExtractedBytes">Maximum cumulative extracted byte size allowed for <c>untracked.zip</c>.</param>
    /// <param name="maxUntrackedEntryCount">Maximum entry count allowed inside <c>untracked.zip</c>.</param>
    public NatsWorkspaceSynchronizer(
        NatsArtifactStore artifactStore,
        SafeGitWorkspaceCloner gitCloner,
        TimeProvider? timeProvider = null,
        long maxUntrackedArchiveBytes = DefaultMaxUntrackedArchiveBytes,
        long maxUntrackedExtractedBytes = DefaultMaxUntrackedExtractedBytes,
        int maxUntrackedEntryCount = DefaultMaxUntrackedEntryCount)
    {
        ArgumentNullException.ThrowIfNull(artifactStore);
        ArgumentNullException.ThrowIfNull(gitCloner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxUntrackedArchiveBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxUntrackedExtractedBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxUntrackedEntryCount);

        _artifactStore = artifactStore;
        _gitCloner = gitCloner;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxUntrackedArchiveBytes = maxUntrackedArchiveBytes;
        _maxUntrackedExtractedBytes = maxUntrackedExtractedBytes;
        _maxUntrackedEntryCount = maxUntrackedEntryCount;
    }

    /// <inheritdoc />
    public async Task<WorkspaceBundleManifest> ExportAsync(
        RunId runId,
        string workingDirectory,
        string? baseCommitSha = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        string fullWorkingDir = Path.GetFullPath(workingDirectory);
        ThrowIfDirectorySymlinkOrMissing(fullWorkingDir, nameof(workingDirectory));

        string headCommitSha = await ResolveHeadCommitShaAsync(fullWorkingDir, ct).ConfigureAwait(false);
        string effectiveBase = string.IsNullOrWhiteSpace(baseCommitSha) ? string.Empty : baseCommitSha.Trim();
        string runToken = SubjectRegistry.SanitizeToken(runId.Value);

        string tempDir = CreateTempDirectory();
        try
        {
            (string? bundleKey, long bundleBytes) = await ExportBundleIfNeededAsync(
                runToken,
                fullWorkingDir,
                effectiveBase,
                headCommitSha,
                tempDir,
                ct).ConfigureAwait(false);

            (string? patchKey, long patchBytes) = await ExportTrackedPatchAsync(
                runToken,
                fullWorkingDir,
                tempDir,
                ct).ConfigureAwait(false);

            (string? untrackedKey, long untrackedBytes) = await ExportUntrackedZipAsync(
                runToken,
                fullWorkingDir,
                tempDir,
                ct).ConfigureAwait(false);

            long totalBytes = bundleBytes + patchBytes + untrackedBytes;
            string manifestSha = ComputeManifestDigest(effectiveBase, headCommitSha, bundleKey, patchKey, untrackedKey, totalBytes);

            return new WorkspaceBundleManifest
            {
                BaseCommitSha = effectiveBase,
                HeadCommitSha = headCommitSha,
                BundleObjectKey = bundleKey,
                TrackedPatchObjectKey = patchKey,
                UntrackedArchiveObjectKey = untrackedKey,
                ManifestSha256 = manifestSha,
                CreatedAtUtc = _timeProvider.GetUtcNow(),
                TotalBytes = totalBytes,
            };
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    /// <inheritdoc />
    public async Task ImportAsync(
        WorkspaceBundleManifest manifest,
        string targetWorkingDirectory,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetWorkingDirectory);
        string fullTargetDir = Path.GetFullPath(targetWorkingDirectory);
        ThrowIfDirectorySymlinkOrMissing(fullTargetDir, nameof(targetWorkingDirectory));

        string tempDir = CreateTempDirectory();
        try
        {
            if (!string.IsNullOrWhiteSpace(manifest.BundleObjectKey))
            {
                await ImportBundleAsync(manifest.BundleObjectKey, manifest.HeadCommitSha, fullTargetDir, tempDir, ct)
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(manifest.TrackedPatchObjectKey))
            {
                await ImportTrackedPatchAsync(manifest.TrackedPatchObjectKey, fullTargetDir, tempDir, ct)
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(manifest.UntrackedArchiveObjectKey))
            {
                await ImportUntrackedArchiveAsync(manifest.UntrackedArchiveObjectKey, fullTargetDir, tempDir, ct)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    /// <summary>
    /// Validates every entry in <paramref name="zipPath"/> against zip-slip, <c>.git/**</c>,
    /// Unix symlinks, APFS case collisions, entry count, and extracted byte limits before extracting
    /// into <paramref name="targetDirectory"/>.
    /// </summary>
    /// <param name="zipPath">Path to the zip archive file.</param>
    /// <param name="targetDirectory">Destination directory.</param>
    /// <param name="maxExtractedBytes">Maximum cumulative extracted bytes permitted.</param>
    /// <param name="maxEntryCount">Maximum number of archive entries permitted.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task ExtractVerifiedUntrackedArchiveAsync(
        string zipPath,
        string targetDirectory,
        long maxExtractedBytes = DefaultMaxUntrackedExtractedBytes,
        int maxEntryCount = DefaultMaxUntrackedEntryCount,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDirectory);

        string targetFullPath = Path.GetFullPath(targetDirectory);
        string targetPrefix = targetFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? targetFullPath
            : string.Concat(targetFullPath, Path.DirectorySeparatorChar);

        FileStream zipStream = new(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        await using (zipStream.ConfigureAwait(false))
        {
            ZipArchive archive = new(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            await using (archive.ConfigureAwait(false))
            {
                ValidateArchiveEntries(archive, targetFullPath, targetPrefix, maxEntryCount);

                long extractedBytes = 0;
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    extractedBytes += await ExtractValidatedEntryAsync(
                        entry,
                        targetFullPath,
                        targetPrefix,
                        maxExtractedBytes - extractedBytes,
                        ct).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<string> ResolveHeadCommitShaAsync(string workingDir, CancellationToken ct)
    {
        (ProcessExitInfo exit, IReadOnlyList<string> lines) = await _gitCloner
            .RunSafeGitCommandCaptureLinesAsync(workingDir, ["rev-parse", "HEAD"], ct)
            .ConfigureAwait(false);
        if (exit.ExitCode != 0 || lines.Count == 0 || string.IsNullOrWhiteSpace(lines[0]))
        {
            throw new AgentProcessException(
                exit.ExitCode,
                exit.StderrTail,
                exit.Reason,
                $"Unable to resolve HEAD commit in '{workingDir}'.");
        }

        string sha = lines[0].Trim();
        ValidateCommitSha(sha);
        return sha;
    }

    private async Task<(string? ObjectKey, long Bytes)> ExportBundleIfNeededAsync(
        string runToken,
        string workingDir,
        string baseCommitSha,
        string headCommitSha,
        string tempDir,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(baseCommitSha)
            && string.Equals(baseCommitSha, headCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            return (null, 0L);
        }

        string bundlePath = Path.Combine(tempDir, "workspace.bundle");
        await _gitCloner.CreateIncrementalBundleAsync(
            workingDir,
            bundlePath,
            baseCommitSha: string.IsNullOrEmpty(baseCommitSha) ? null : baseCommitSha,
            targetRef: "HEAD",
            ct).ConfigureAwait(false);

        return await UploadContentAddressedFileAsync(
            $"ws.{runToken}.bundle",
            bundlePath,
            "application/x-git-bundle",
            "git workspace bundle",
            ct).ConfigureAwait(false);
    }

    private async Task<(string? ObjectKey, long Bytes)> ExportTrackedPatchAsync(
        string runToken,
        string workingDir,
        string tempDir,
        CancellationToken ct)
    {
        string patchPath = Path.Combine(tempDir, "tracked.patch");
        ProcessExitInfo exit = await _gitCloner
            .RunSafeGitCommandAsync(workingDir, ["diff", "--binary", $"--output={patchPath}", "HEAD"], ct)
            .ConfigureAwait(false);
        if (exit.ExitCode != 0)
        {
            throw new AgentProcessException(
                exit.ExitCode,
                exit.StderrTail,
                exit.Reason,
                $"Failed to generate tracked patch (exit {exit.ExitCode}).");
        }

        if (!File.Exists(patchPath) || new FileInfo(patchPath).Length == 0)
        {
            return (null, 0L);
        }

        return await UploadContentAddressedFileAsync(
            $"ws.{runToken}.tracked",
            patchPath,
            "text/x-diff",
            "tracked binary patch",
            ct).ConfigureAwait(false);
    }

    private async Task<(string? ObjectKey, long Bytes)> ExportUntrackedZipAsync(
        string runToken,
        string workingDir,
        string tempDir,
        CancellationToken ct)
    {
        (ProcessExitInfo exit, IReadOnlyList<string> lines) = await _gitCloner
            .RunSafeGitCommandCaptureLinesAsync(
                workingDir,
                ["-c", "core.quotepath=false", "ls-files", "--others", "--exclude-standard"],
                ct)
            .ConfigureAwait(false);
        if (exit.ExitCode != 0)
        {
            throw new AgentProcessException(
                exit.ExitCode,
                exit.StderrTail,
                exit.Reason,
                $"Failed to enumerate untracked files (exit {exit.ExitCode}).");
        }

        string zipPath = Path.Combine(tempDir, "untracked.zip");
        int entryCount = await BuildSafeUntrackedZipAsync(workingDir, lines, zipPath, ct).ConfigureAwait(false);
        if (entryCount == 0)
        {
            return (null, 0L);
        }

        long zipBytes = new FileInfo(zipPath).Length;
        if (zipBytes > _maxUntrackedArchiveBytes)
        {
            throw new InvalidOperationException(
                $"Untracked archive size ({zipBytes} bytes) exceeds cap ({_maxUntrackedArchiveBytes} bytes).");
        }

        return await UploadContentAddressedFileAsync(
            $"ws.{runToken}.untracked",
            zipPath,
            "application/zip",
            "untracked workspace archive",
            ct).ConfigureAwait(false);
    }

    private async Task<int> BuildSafeUntrackedZipAsync(
        string workingDir,
        IReadOnlyList<string> relativePaths,
        string zipPath,
        CancellationToken ct)
    {
        string workingPrefix = workingDir.EndsWith(Path.DirectorySeparatorChar)
            ? workingDir
            : string.Concat(workingDir, Path.DirectorySeparatorChar);
        HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);
        long cumulativeBytes = 0;
        int count = 0;

        FileStream zipStream = new(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
        await using (zipStream.ConfigureAwait(false))
        {
            ZipArchive archive = new(zipStream, ZipArchiveMode.Create, leaveOpen: true);
            await using (archive.ConfigureAwait(false))
            {
                foreach (string rawLine in relativePaths)
                {
                    ct.ThrowIfCancellationRequested();
                    string? addedPath = await TryAddUntrackedFileAsync(
                        archive,
                        workingDir,
                        workingPrefix,
                        rawLine,
                        seenPaths,
                        count,
                        cumulativeBytes,
                        ct).ConfigureAwait(false);
                    if (addedPath is not null)
                    {
                        cumulativeBytes += new FileInfo(addedPath).Length;
                        count++;
                    }
                }
            }
        }

        return count;
    }

    private async Task<string?> TryAddUntrackedFileAsync(
        ZipArchive archive,
        string workingDir,
        string workingPrefix,
        string rawLine,
        HashSet<string> seenPaths,
        int currentCount,
        long cumulativeBytes,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return null;
        }

        string entryName = rawLine.Replace('\\', '/');
        ValidateRelativePathSafety(entryName);

        string fullPath = Path.GetFullPath(Path.Combine(workingDir, entryName.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullPath.StartsWith(workingPrefix, GetPathComparison()))
        {
            throw new InvalidDataException($"Untracked path '{entryName}' escapes workspace directory.");
        }

        if (!File.Exists(fullPath) || IsSymlinkOrReparsePoint(fullPath) || HasSymlinkParentWithin(fullPath, workingDir))
        {
            return null;
        }

        if (!seenPaths.Add(entryName))
        {
            throw new InvalidOperationException($"APFS case collision detected for untracked path '{entryName}'.");
        }

        if (currentCount + 1 > _maxUntrackedEntryCount)
        {
            throw new InvalidOperationException($"Untracked entry count exceeds cap ({_maxUntrackedEntryCount}).");
        }

        long fileLength = new FileInfo(fullPath).Length;
        if (cumulativeBytes + fileLength > _maxUntrackedExtractedBytes)
        {
            throw new InvalidOperationException(
                $"Untracked workspace size exceeds cap ({_maxUntrackedExtractedBytes} bytes).");
        }

        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
        Stream entryStream = await entry.OpenAsync(ct).ConfigureAwait(false);
        await using (entryStream.ConfigureAwait(false))
        {
            FileStream source = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
            await using (source.ConfigureAwait(false))
            {
                await source.CopyToAsync(entryStream, 81920, ct).ConfigureAwait(false);
            }
        }

        return fullPath;
    }

    private async Task ImportBundleAsync(
        string objectKey,
        string headCommitSha,
        string targetDir,
        string tempDir,
        CancellationToken ct)
    {
        string bundlePath = Path.Combine(tempDir, "workspace.bundle");
        await DownloadVerifiedFileAsync(objectKey, bundlePath, DefaultMaxBundleOrPatchBytes, ct).ConfigureAwait(false);
        await _gitCloner.ApplyVerifiedBundleAsync(targetDir, bundlePath, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(headCommitSha))
        {
            string sha = headCommitSha.Trim();
            ValidateCommitSha(sha);
            ProcessExitInfo exit = await _gitCloner
                .RunSafeGitCommandAsync(targetDir, ["checkout", "--force", "--detach", sha], ct)
                .ConfigureAwait(false);
            if (exit.ExitCode != 0)
            {
                throw new AgentProcessException(
                    exit.ExitCode,
                    exit.StderrTail,
                    exit.Reason,
                    $"Failed to checkout bundle commit '{sha}' (exit {exit.ExitCode}).");
            }
        }
    }

    private async Task ImportTrackedPatchAsync(
        string objectKey,
        string targetDir,
        string tempDir,
        CancellationToken ct)
    {
        string patchPath = Path.Combine(tempDir, "tracked.patch");
        await DownloadVerifiedFileAsync(objectKey, patchPath, DefaultMaxBundleOrPatchBytes, ct).ConfigureAwait(false);
        ProcessExitInfo exit = await _gitCloner
            .RunSafeGitCommandAsync(targetDir, ["apply", "--binary", "--whitespace=nowarn", patchPath], ct)
            .ConfigureAwait(false);
        if (exit.ExitCode != 0)
        {
            throw new AgentProcessException(
                exit.ExitCode,
                exit.StderrTail,
                exit.Reason,
                $"Failed to apply tracked patch (exit {exit.ExitCode}).");
        }
    }

    private async Task ImportUntrackedArchiveAsync(
        string objectKey,
        string targetDir,
        string tempDir,
        CancellationToken ct)
    {
        string zipPath = Path.Combine(tempDir, "untracked.zip");
        await DownloadVerifiedFileAsync(objectKey, zipPath, _maxUntrackedArchiveBytes, ct).ConfigureAwait(false);
        await ExtractVerifiedUntrackedArchiveAsync(
            zipPath,
            targetDir,
            _maxUntrackedExtractedBytes,
            _maxUntrackedEntryCount,
            ct).ConfigureAwait(false);
    }

    private async Task<(string ObjectKey, long Bytes)> UploadContentAddressedFileAsync(
        string keyPrefix,
        string filePath,
        string contentType,
        string description,
        CancellationToken ct)
    {
        string sha256Hex;
        FileStream hashStream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        await using (hashStream.ConfigureAwait(false))
        {
            byte[] digest = await SHA256.HashDataAsync(hashStream, ct).ConfigureAwait(false);
            sha256Hex = Convert.ToHexStringLower(digest);
        }

        string objectKey = $"{keyPrefix}.{sha256Hex}";
        FileStream uploadStream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        await using (uploadStream.ConfigureAwait(false))
        {
            (_, _, long sizeBytes) = await _artifactStore
                .PutObjectStreamAsync(objectKey, uploadStream, contentType, description, ct)
                .ConfigureAwait(false);
            return (objectKey, sizeBytes);
        }
    }

    private async Task DownloadVerifiedFileAsync(
        string objectKey,
        string destinationPath,
        long maxSizeBytes,
        CancellationToken ct)
    {
        string? expectedSha256 = TryExtractTrailingSha256(objectKey);
        FileStream destination = new(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
        await using (destination.ConfigureAwait(false))
        {
            await _artifactStore
                .DownloadObjectStreamAsync(objectKey, destination, expectedSha256, maxSizeBytes, ct)
                .ConfigureAwait(false);
        }
    }

    private static void ValidateArchiveEntries(
        ZipArchive archive,
        string targetFullPath,
        string targetPrefix,
        int maxEntryCount)
    {
        if (archive.Entries.Count > maxEntryCount)
        {
            throw new InvalidOperationException(
                $"Untracked archive entry count ({archive.Entries.Count}) exceeds limit ({maxEntryCount}).");
        }

        HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);
        StringComparison comparison = GetPathComparison();

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ValidateZipEntrySafety(entry);
            string normalized = entry.FullName.Replace('\\', '/').TrimEnd('/');
            if (!seenPaths.Add(normalized))
            {
                throw new InvalidOperationException(
                    $"Untracked archive contains duplicate or case-colliding path '{entry.FullName}'.");
            }

            string relativeOsPath = entry.FullName.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar);
            string resolvedPath = Path.GetFullPath(Path.Combine(targetFullPath, relativeOsPath));
            if (!resolvedPath.StartsWith(targetPrefix, comparison)
                && !string.Equals(resolvedPath, targetFullPath, comparison))
            {
                throw new InvalidDataException(
                    $"Archive entry '{entry.FullName}' escapes extraction directory (zip-slip rejected).");
            }
        }
    }

    private static void ValidateZipEntrySafety(ZipArchiveEntry entry)
    {
        int unixFileType = (entry.ExternalAttributes >> 16) & UnixFileTypeMask;
        if (unixFileType == UnixSymlinkFileType)
        {
            throw new InvalidDataException($"Archive entry '{entry.FullName}' is a symbolic link (rejected).");
        }

        ValidateRelativePathSafety(entry.FullName);
    }

    private static void ValidateRelativePathSafety(string rawName)
    {
        if (string.IsNullOrEmpty(rawName))
        {
            throw new InvalidDataException("Archive contains an entry with an empty path.");
        }

        if (Path.IsPathRooted(rawName) || rawName.StartsWith('/') || rawName.StartsWith('\\'))
        {
            throw new InvalidDataException($"Archive entry '{rawName}' uses a rooted path (rejected).");
        }

        if (rawName.Length >= 2 && char.IsAsciiLetter(rawName[0]) && rawName[1] == ':')
        {
            throw new InvalidDataException($"Archive entry '{rawName}' uses a drive-qualified path (rejected).");
        }

        ReadOnlySpan<char> nameSpan = rawName.AsSpan();
        foreach (Range range in nameSpan.SplitAny(PathSeparators))
        {
            ReadOnlySpan<char> segment = nameSpan[range];
            if (segment.IsEmpty)
            {
                continue;
            }

            if (segment.Equals("..", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Archive entry '{rawName}' contains a parent-directory segment (rejected).");
            }

            if (segment.Equals(".git", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Archive entry '{rawName}' targets '.git' metadata (rejected).");
            }
        }
    }

    private static async Task<long> ExtractValidatedEntryAsync(
        ZipArchiveEntry entry,
        string targetFullPath,
        string targetPrefix,
        long remainingBytes,
        CancellationToken ct)
    {
        string normalized = entry.FullName.Replace('\\', '/');
        bool isDirectory = normalized.EndsWith('/');
        string destinationPath = Path.GetFullPath(
            Path.Combine(targetFullPath, normalized.Replace('/', Path.DirectorySeparatorChar)));

        if (!destinationPath.StartsWith(targetPrefix, GetPathComparison())
            && !string.Equals(destinationPath, targetFullPath, GetPathComparison()))
        {
            throw new InvalidDataException($"Archive entry '{entry.FullName}' escapes extraction directory.");
        }

        if (HasSymlinkParentWithin(destinationPath, targetFullPath))
        {
            throw new InvalidDataException($"Destination parent for '{entry.FullName}' is a symbolic link (rejected).");
        }

        if (isDirectory)
        {
            Directory.CreateDirectory(destinationPath);
            return 0L;
        }

        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        if (File.Exists(destinationPath) && IsSymlinkOrReparsePoint(destinationPath))
        {
            throw new InvalidDataException($"Existing destination '{entry.FullName}' is a symbolic link (rejected).");
        }

        return await CopyEntryWithByteLimitAsync(entry, destinationPath, remainingBytes, ct).ConfigureAwait(false);
    }

    private static async Task<long> CopyEntryWithByteLimitAsync(
        ZipArchiveEntry entry,
        string destinationPath,
        long remainingBytes,
        CancellationToken ct)
    {
        const int bufferSize = 81920;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        long written = 0;

        try
        {
            Stream source = await entry.OpenAsync(ct).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                FileStream destination = new(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: bufferSize, useAsync: true);
                await using (destination.ConfigureAwait(false))
                {
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(0, bufferSize), ct).ConfigureAwait(false)) > 0)
                    {
                        written += read;
                        if (written > remainingBytes)
                        {
                            throw new InvalidOperationException("Extracted untracked archive exceeds configured byte cap.");
                        }

                        await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return written;
    }

    private static bool IsSymlinkOrReparsePoint(string path)
    {
        FileSystemInfo? info = Directory.Exists(path) ? new DirectoryInfo(path) : File.Exists(path) ? new FileInfo(path) : null;
        return info is not null && (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    private static bool HasSymlinkParentWithin(string path, string rootDirectory)
    {
        string fullRoot = Path.GetFullPath(rootDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? current = Path.GetDirectoryName(Path.GetFullPath(path));
        StringComparison comparison = GetPathComparison();

        while (!string.IsNullOrEmpty(current)
               && current.Length > fullRoot.Length
               && current.StartsWith(fullRoot, comparison))
        {
            if (IsSymlinkOrReparsePoint(current))
            {
                return true;
            }

            current = Path.GetDirectoryName(current);
        }

        return false;
    }

    private static void ThrowIfDirectorySymlinkOrMissing(string fullPath, string paramName)
    {
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"Workspace directory '{fullPath}' does not exist.");
        }

        if (IsSymlinkOrReparsePoint(fullPath))
        {
            throw new ArgumentException($"Workspace directory '{fullPath}' cannot be a symlink or reparse point.", paramName);
        }
    }

    private static void ValidateCommitSha(string sha)
    {
        if (sha.StartsWith('-') || sha.Length is < 7 or > 64 || !IsHexString(sha))
        {
            throw new InvalidDataException($"Invalid Git commit SHA '{sha}'.");
        }
    }

    private static string? TryExtractTrailingSha256(string objectKey)
    {
        int lastDot = objectKey.LastIndexOf('.');
        if (lastDot < 0)
        {
            return null;
        }

        string candidate = objectKey[(lastDot + 1)..];
        return candidate.Length == Sha256HexLength && IsHexString(candidate) ? candidate.ToLowerInvariant() : null;
    }

    private static bool IsHexString(string value)
    {
        foreach (char ch in value)
        {
            bool isHex = ch is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private static string ComputeManifestDigest(
        string baseCommitSha,
        string headCommitSha,
        string? bundleKey,
        string? patchKey,
        string? untrackedKey,
        long totalBytes)
    {
        string canonical = string.Join('\n', baseCommitSha, headCommitSha, bundleKey ?? string.Empty, patchKey ?? string.Empty, untrackedKey ?? string.Empty, totalBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        (string digest, _) = NatsArtifactStore.ComputeUtf8Sha256HexAndByteCount(canonical.AsSpan());
        return digest;
    }

    private static StringComparison GetPathComparison() =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-ws-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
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
