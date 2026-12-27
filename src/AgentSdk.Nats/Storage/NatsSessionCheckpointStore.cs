using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Nats.Fabric;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Storage;

/// <summary>
/// Persists portable, credential-free session checkpoints in <c>&lt;P&gt;_ARTIFACTS</c> as immutable
/// <c>ckpt.&lt;sid&gt;.&lt;agentEpoch&gt;.&lt;sha256&gt;</c> blobs paired with a single-hop
/// <c>ckpt.latest.&lt;sid&gt;</c> alias link and KV manifest record.
/// </summary>
public sealed class NatsSessionCheckpointStore : ISessionCheckpointStore
{
    private const int UnixFileTypeMask = 0xF000;
    private const int UnixSymlinkFileType = 0xA000;
    private static readonly SearchValues<char> PathSeparators = SearchValues.Create(['/', '\\']);
    private static ReadOnlySpan<byte> SqliteMagicHeader => "SQLite format 3\0"u8;

    private readonly NatsArtifactStore _artifactStore;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsSessionCheckpointStore"/>.
    /// </summary>
    /// <param name="artifactStore">Backing NATS Object Store and KV metadata store.</param>
    /// <param name="timeProvider">Optional time provider for checkpoint timestamps.</param>
    public NatsSessionCheckpointStore(NatsArtifactStore artifactStore, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(artifactStore);
        _artifactStore = artifactStore;
        _timeProvider = timeProvider ?? artifactStore.TimeProvider;
    }

    /// <inheritdoc />
    public async Task<SessionCheckpointManifest> SaveAsync(
        SessionCheckpointManifest manifest,
        Stream archiveStream,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(archiveStream);

        string tempDir = CreateTempDirectory();
        try
        {
            string tempPath = Path.Combine(tempDir, "checkpoint.zip");
            (string sha256Hex, long sizeBytes) = await BufferAndHashStreamAsync(archiveStream, tempPath, ct)
                .ConfigureAwait(false);

            string immutableKey = BuildImmutableKey(manifest.SessionId, manifest.AgentEpoch, sha256Hex);
            string latestLinkKey = BuildLatestLinkKey(manifest.SessionId);

            FileStream uploadStream = new(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
            await using (uploadStream.ConfigureAwait(false))
            {
                await _artifactStore.PutObjectStreamAsync(
                    immutableKey,
                    uploadStream,
                    contentType: "application/zip",
                    description: $"session checkpoint {manifest.SessionId.Value} epoch {manifest.AgentEpoch}",
                    ct).ConfigureAwait(false);
            }

            await _artifactStore.AddLinkAsync(latestLinkKey, immutableKey, ct).ConfigureAwait(false);

            SessionCheckpointManifest finalized = manifest with
            {
                ObjectKey = immutableKey,
                Sha256 = sha256Hex,
                SizeBytes = sizeBytes,
                CreatedAtUtc = manifest.CreatedAtUtc == default ? _timeProvider.GetUtcNow() : manifest.CreatedAtUtc,
            };

            INatsKVStore metaStore = await _artifactStore.Provisioner
                .GetKvStoreAsync(_artifactStore.Subjects.MetaBucket, ct)
                .ConfigureAwait(false);
            ReadOnlyMemory<byte> metaBytes = _artifactStore.Serializer.Serialize(finalized);
            await metaStore.PutAsync(latestLinkKey, metaBytes, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ct).ConfigureAwait(false);

            return finalized;
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    /// <inheritdoc />
    public async Task<SessionCheckpointManifest?> TryGetLatestManifestAsync(
        SessionId sessionId,
        CancellationToken ct = default)
    {
        string latestLinkKey = BuildLatestLinkKey(sessionId);
        INatsKVStore metaStore = await _artifactStore.Provisioner
            .GetKvStoreAsync(_artifactStore.Subjects.MetaBucket, ct)
            .ConfigureAwait(false);

        try
        {
            NatsKVEntry<byte[]> entry = await metaStore
                .GetEntryAsync(latestLinkKey, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
                .ConfigureAwait(false);
            if (entry.Operation == NatsKVOperation.Put && entry.Value is not null)
            {
                return _artifactStore.Serializer.Deserialize<SessionCheckpointManifest>(entry.Value);
            }
        }
        catch (NatsKVKeyNotFoundException)
        {
        }
        catch (NatsKVKeyDeletedException)
        {
        }

        return null;
    }

    /// <inheritdoc />
    public async Task DownloadAsync(
        SessionCheckpointManifest manifest,
        Stream destination,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(destination);
        if (string.IsNullOrWhiteSpace(manifest.ObjectKey))
        {
            throw new ArgumentException("ObjectKey must not be empty or whitespace.", nameof(manifest));
        }

        long? maxSize = manifest.SizeBytes > 0 ? manifest.SizeBytes : null;
        await _artifactStore
            .DownloadObjectStreamAsync(manifest.ObjectKey, destination, manifest.Sha256, maxSize, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a credential-free checkpoint archive from <paramref name="configDirectory"/> and saves it.
    /// </summary>
    /// <param name="sessionId">Owning session identifier.</param>
    /// <param name="provider">Provider owning the checkpoint format.</param>
    /// <param name="agentEpoch">Current agent process epoch.</param>
    /// <param name="configDirectory">Isolated session configuration directory.</param>
    /// <param name="vendorSessionId">Optional provider-native vendor session identifier.</param>
    /// <param name="workingDirectory">Optional source working directory for <c>&lt;encoded-cwd&gt;</c> remapping.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The finalized stored checkpoint manifest.</returns>
    public async Task<SessionCheckpointManifest> ExportFromConfigDirectoryAsync(
        SessionId sessionId,
        AgentProviderId provider,
        ulong agentEpoch,
        string configDirectory,
        string? vendorSessionId = null,
        string? workingDirectory = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        string fullConfigDir = Path.GetFullPath(configDirectory);
        if (!Directory.Exists(fullConfigDir))
        {
            throw new DirectoryNotFoundException($"Session config directory '{fullConfigDir}' does not exist.");
        }

        string tempDir = CreateTempDirectory();
        try
        {
            string zipPath = Path.Combine(tempDir, "checkpoint.zip");
            await BuildCheckpointArchiveAsync(provider, fullConfigDir, vendorSessionId ?? sessionId.Value, zipPath, ct)
                .ConfigureAwait(false);

            SessionCheckpointManifest seed = new()
            {
                SessionId = sessionId,
                Provider = provider,
                AgentEpoch = agentEpoch,
                VendorSessionId = vendorSessionId,
                SourceEncodedWorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                    ? null
                    : EncodeWorkingDirectory(workingDirectory),
                ObjectKey = string.Empty,
                Sha256 = string.Empty,
                SizeBytes = 0,
                CreatedAtUtc = _timeProvider.GetUtcNow(),
            };

            FileStream zipStream = new(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
            await using (zipStream.ConfigureAwait(false))
            {
                return await SaveAsync(seed, zipStream, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    /// <summary>
    /// Downloads, verifies, and restores a session checkpoint into <paramref name="targetConfigDirectory"/>,
    /// remapping <c>&lt;encoded-cwd&gt;</c> segments for <c>claude</c> and <c>grok</c>.
    /// </summary>
    /// <param name="manifest">Checkpoint manifest to restore.</param>
    /// <param name="targetConfigDirectory">Destination session configuration directory.</param>
    /// <param name="targetWorkingDirectory">Optional destination working directory for <c>&lt;encoded-cwd&gt;</c> remapping.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task RestoreToConfigDirectoryAsync(
        SessionCheckpointManifest manifest,
        string targetConfigDirectory,
        string? targetWorkingDirectory = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetConfigDirectory);

        string fullTargetDir = Path.GetFullPath(targetConfigDirectory);
        Directory.CreateDirectory(fullTargetDir);

        string tempDir = CreateTempDirectory();
        try
        {
            string zipPath = Path.Combine(tempDir, "checkpoint.zip");
            FileStream downloadStream = new(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
            await using (downloadStream.ConfigureAwait(false))
            {
                await DownloadAsync(manifest, downloadStream, ct).ConfigureAwait(false);
            }

            string? targetEncodedCwd = string.IsNullOrWhiteSpace(targetWorkingDirectory)
                ? null
                : EncodeWorkingDirectory(targetWorkingDirectory);

            await ExtractCheckpointArchiveAsync(
                zipPath,
                fullTargetDir,
                manifest.Provider,
                manifest.SourceEncodedWorkingDirectory,
                targetEncodedCwd,
                ct).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    /// <summary>
    /// Encodes a working directory path into the dash-delimited token used by <c>claude</c> and <c>grok</c>.
    /// </summary>
    /// <param name="workingDirectory">Working directory path.</param>
    /// <returns>The normalized encoded token.</returns>
    public static string EncodeWorkingDirectory(string workingDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        string normalized = Path.GetFullPath(workingDirectory).TrimEnd('/', '\\');
        StringBuilder builder = new(normalized.Length);
        foreach (char ch in normalized)
        {
            bool replace = ch is '/' or '\\' or ':' or '.' || char.IsWhiteSpace(ch);
            builder.Append(replace ? '-' : ch);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Returns <see langword="true"/> when a relative checkpoint path matches excluded credentials,
    /// locks, logs, or <c>skill-bin/</c> artifacts.
    /// </summary>
    /// <param name="relativePath">Relative path inside a session configuration directory.</param>
    /// <returns><see langword="true"/> if excluded; otherwise <see langword="false"/>.</returns>
    public static bool ShouldExcludeCheckpointPath(string relativePath)
    {
        ReadOnlySpan<char> path = relativePath.AsSpan();
        ReadOnlySpan<char> lastSegment = ReadOnlySpan<char>.Empty;

        foreach (Range range in path.SplitAny(PathSeparators))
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

    /// <summary>Builds the immutable object key <c>ckpt.&lt;sid&gt;.&lt;agentEpoch&gt;.&lt;sha256&gt;</c>.</summary>
    public static string BuildImmutableKey(SessionId sessionId, ulong agentEpoch, string sha256Hex) =>
        $"ckpt.{SubjectRegistry.SanitizeToken(sessionId.Value)}.{agentEpoch}.{sha256Hex.Trim().ToLowerInvariant()}";

    /// <summary>Builds the latest alias link key <c>ckpt.latest.&lt;sid&gt;</c>.</summary>
    public static string BuildLatestLinkKey(SessionId sessionId) =>
        $"ckpt.latest.{SubjectRegistry.SanitizeToken(sessionId.Value)}";

    private static async Task BuildCheckpointArchiveAsync(
        AgentProviderId provider,
        string fullConfigDir,
        string effectiveSessionId,
        string zipPath,
        CancellationToken ct)
    {
        FileStream zipStream = new(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);
        await using (zipStream.ConfigureAwait(false))
        {
            ZipArchive archive = new(zipStream, ZipArchiveMode.Create, leaveOpen: true);
            await using (archive.ConfigureAwait(false))
            {
                if (provider == AgentProviderId.Antigravity)
                {
                    await AddAntigravityConversationDbAsync(archive, fullConfigDir, effectiveSessionId, ct)
                        .ConfigureAwait(false);
                    return;
                }

                foreach (string filePath in Directory.EnumerateFiles(fullConfigDir, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    if (IsSymlinkOrReparsePoint(filePath))
                    {
                        continue;
                    }

                    string relativePath = Path.GetRelativePath(fullConfigDir, filePath).Replace('\\', '/');
                    if (ShouldExcludeCheckpointPath(relativePath))
                    {
                        continue;
                    }

                    await AddFileToZipAsync(archive, filePath, relativePath, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task AddAntigravityConversationDbAsync(
        ZipArchive archive,
        string fullConfigDir,
        string sessionIdSegment,
        CancellationToken ct)
    {
        ValidateSessionSegment(sessionIdSegment);
        string relativeDbPath = Path.Combine("home", ".gemini", "antigravity-cli", "conversations", $"{sessionIdSegment}.db");
        string fullDbPath = Path.Combine(fullConfigDir, relativeDbPath);
        if (!File.Exists(fullDbPath))
        {
            return;
        }

        if (IsSymlinkOrReparsePoint(fullDbPath))
        {
            throw new InvalidDataException($"Conversation database '{fullDbPath}' cannot be a symbolic link.");
        }

        await VerifySqliteMagicHeaderAsync(fullDbPath, ct).ConfigureAwait(false);
        string entryName = relativeDbPath.Replace('\\', '/');
        await AddFileToZipAsync(archive, fullDbPath, entryName, ct).ConfigureAwait(false);
    }

    private static async Task ExtractCheckpointArchiveAsync(
        string zipPath,
        string targetFullDir,
        AgentProviderId provider,
        string? sourceEncodedCwd,
        string? targetEncodedCwd,
        CancellationToken ct)
    {
        string targetPrefix = targetFullDir.EndsWith(Path.DirectorySeparatorChar)
            ? targetFullDir
            : string.Concat(targetFullDir, Path.DirectorySeparatorChar);

        FileStream zipStream = new(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        await using (zipStream.ConfigureAwait(false))
        {
            ZipArchive archive = new(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            await using (archive.ConfigureAwait(false))
            {
                List<(ZipArchiveEntry Entry, string RemappedPath)> plan = BuildValidatedRestorePlan(
                    archive,
                    targetFullDir,
                    targetPrefix,
                    provider,
                    sourceEncodedCwd,
                    targetEncodedCwd);

                foreach ((ZipArchiveEntry entry, string remappedPath) in plan)
                {
                    ct.ThrowIfCancellationRequested();
                    await ExtractPlannedEntryAsync(entry, remappedPath, targetFullDir, provider, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private static List<(ZipArchiveEntry Entry, string RemappedPath)> BuildValidatedRestorePlan(
        ZipArchive archive,
        string targetFullDir,
        string targetPrefix,
        AgentProviderId provider,
        string? sourceEncodedCwd,
        string? targetEncodedCwd)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        List<(ZipArchiveEntry, string)> plan = new(archive.Entries.Count);

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ValidateZipEntrySafety(entry);
            string normalized = entry.FullName.Replace('\\', '/');
            if (ShouldExcludeCheckpointPath(normalized))
            {
                throw new InvalidDataException($"Checkpoint archive contains disallowed path '{entry.FullName}'.");
            }

            string remapped = RemapEncodedWorkingDirectory(normalized, provider, sourceEncodedCwd, targetEncodedCwd);
            string key = remapped.TrimEnd('/');
            if (!seen.Add(key))
            {
                throw new InvalidOperationException($"Checkpoint archive contains duplicate or case-colliding path '{remapped}'.");
            }

            string resolved = Path.GetFullPath(Path.Combine(targetFullDir, remapped.Replace('/', Path.DirectorySeparatorChar)));
            if (!resolved.StartsWith(targetPrefix, comparison) && !string.Equals(resolved, targetFullDir, comparison))
            {
                throw new InvalidDataException($"Checkpoint entry '{entry.FullName}' escapes config directory.");
            }

            plan.Add((entry, remapped));
        }

        return plan;
    }

    private static async Task ExtractPlannedEntryAsync(
        ZipArchiveEntry entry,
        string remappedPath,
        string targetFullDir,
        AgentProviderId provider,
        CancellationToken ct)
    {
        bool isDirectory = remappedPath.EndsWith('/');
        string destination = Path.GetFullPath(Path.Combine(targetFullDir, remappedPath.Replace('/', Path.DirectorySeparatorChar)));
        if (isDirectory)
        {
            Directory.CreateDirectory(destination);
            return;
        }

        string? parentDir = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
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

        if (provider == AgentProviderId.Antigravity && destination.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
        {
            await VerifySqliteMagicHeaderAsync(destination, ct).ConfigureAwait(false);
        }
    }

    private static string RemapEncodedWorkingDirectory(
        string normalizedPath,
        AgentProviderId provider,
        string? sourceEncodedCwd,
        string? targetEncodedCwd)
    {
        if (string.IsNullOrWhiteSpace(sourceEncodedCwd)
            || string.IsNullOrWhiteSpace(targetEncodedCwd)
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
        string sourcePrefix = $"{sourceEncodedCwd}/";
        if (rest.StartsWith(sourcePrefix, StringComparison.Ordinal))
        {
            return string.Concat(prefix, targetEncodedCwd, "/", rest[sourcePrefix.Length..]);
        }

        return string.Equals(rest, sourceEncodedCwd, StringComparison.Ordinal)
            ? string.Concat(prefix, targetEncodedCwd)
            : normalizedPath;
    }

    private static async Task<(string Sha256Hex, long SizeBytes)> BufferAndHashStreamAsync(
        Stream source,
        string tempPath,
        CancellationToken ct)
    {
        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        const int bufferSize = 81920;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        long totalBytes = 0;

        try
        {
            FileStream output = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: bufferSize, useAsync: true);
            await using (output.ConfigureAwait(false))
            {
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, bufferSize), ct).ConfigureAwait(false)) > 0)
                {
                    hasher.AppendData(buffer.AsSpan(0, read));
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    totalBytes += read;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        hasher.GetHashAndReset(hash);
        return (Convert.ToHexStringLower(hash), totalBytes);
    }

    private static async Task VerifySqliteMagicHeaderAsync(string dbPath, CancellationToken ct)
    {
        byte[] header = new byte[SqliteMagicHeader.Length];
        FileStream stream = new(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 64, useAsync: true);
        await using (stream.ConfigureAwait(false))
        {
            int read = await stream.ReadAsync(header, ct).ConfigureAwait(false);
            if (read < SqliteMagicHeader.Length || !header.AsSpan().SequenceEqual(SqliteMagicHeader))
            {
                throw new InvalidDataException($"File '{dbPath}' is not a valid SQLite 3 database snapshot.");
            }
        }
    }

    private static async Task AddFileToZipAsync(ZipArchive archive, string filePath, string entryName, CancellationToken ct)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
        Stream entryStream = await entry.OpenAsync(ct).ConfigureAwait(false);
        await using (entryStream.ConfigureAwait(false))
        {
            FileStream source = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 81920, useAsync: true);
            await using (source.ConfigureAwait(false))
            {
                await source.CopyToAsync(entryStream, 81920, ct).ConfigureAwait(false);
            }
        }
    }

    private static void ValidateZipEntrySafety(ZipArchiveEntry entry)
    {
        string rawName = entry.FullName;
        if (string.IsNullOrEmpty(rawName)
            || Path.IsPathRooted(rawName)
            || rawName.StartsWith('/')
            || rawName.StartsWith('\\')
            || (rawName.Length >= 2 && char.IsAsciiLetter(rawName[0]) && rawName[1] == ':'))
        {
            throw new InvalidDataException($"Checkpoint archive entry '{rawName}' uses an unsafe path.");
        }

        ReadOnlySpan<char> nameSpan = rawName.AsSpan();
        foreach (Range range in nameSpan.SplitAny(PathSeparators))
        {
            ReadOnlySpan<char> segment = nameSpan[range];
            if (!segment.IsEmpty && segment.Equals("..", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Checkpoint archive entry '{rawName}' contains a parent-directory segment.");
            }
        }

        int unixFileType = (entry.ExternalAttributes >> 16) & UnixFileTypeMask;
        if (unixFileType == UnixSymlinkFileType)
        {
            throw new InvalidDataException($"Checkpoint archive entry '{rawName}' is a symbolic link.");
        }
    }

    private static void ValidateSessionSegment(string sessionIdSegment)
    {
        if (string.IsNullOrWhiteSpace(sessionIdSegment)
            || string.Equals(sessionIdSegment, ".", StringComparison.Ordinal)
            || string.Equals(sessionIdSegment, "..", StringComparison.Ordinal)
            || sessionIdSegment.AsSpan().ContainsAny(PathSeparators)
            || sessionIdSegment.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid session identifier segment '{sessionIdSegment}'.", nameof(sessionIdSegment));
        }
    }

    private static bool IsSymlinkOrReparsePoint(string path)
    {
        FileSystemInfo? info = File.Exists(path) ? new FileInfo(path) : Directory.Exists(path) ? new DirectoryInfo(path) : null;
        return info is not null && (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint));
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-ckpt-{Guid.NewGuid():N}");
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
