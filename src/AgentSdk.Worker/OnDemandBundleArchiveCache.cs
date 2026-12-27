using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Storage;

namespace AgentSdk.Worker;

/// <summary>
/// Content-addressed local cache pulling and extracting SHA-256 verified zip bundle archives
/// on demand from <see cref="NatsArtifactStore"/> with strict zip-slip, symlink, case-collision
/// protection, post-extract manifest SHA-256 verification, and LRU/TTL eviction bounds.
/// </summary>
public sealed class OnDemandBundleArchiveCache : IDisposable
{
    private const int Sha256HexLength = 64;
    private const string ExtractedMarkerFileName = ".extracted";
    private const string StagingDirectoryName = ".staging";
    private const int UnixFileTypeMask = 0xF000;
    private const int UnixSymlinkFileType = 0xA000;
    private const int DefaultMaxCachedBundles = 64;
    private const long DefaultMaxTotalCachedBytes = 1024L * 1024L * 1024L;
    private const int StripeCount = 64;
    private const int StripeMask = StripeCount - 1;
    private static readonly SearchValues<char> PathSeparators = SearchValues.Create(['/', '\\']);
    private static readonly TimeSpan DefaultEntryTtl = TimeSpan.FromHours(24);

    private readonly NatsArtifactStore _artifactStore;
    private readonly string _cacheRootDirectory;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim[] _downloadGates = CreateStripedGates();
    private readonly ConcurrentDictionary<string, CacheEntryState> _entryStates = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _evictionGate = new(1, 1);

    /// <summary>
    /// Initializes a new instance of <see cref="OnDemandBundleArchiveCache"/>.
    /// </summary>
    /// <param name="artifactStore">Artifact store providing SHA-256 verified archive bytes.</param>
    /// <param name="cacheRootDirectory">Local directory where extracted archives are cached by digest.</param>
    /// <param name="capabilityRegistry">Optional watchable capability registry associated with the cache.</param>
    /// <param name="timeProvider">Optional clock used for TTL and LRU eviction decisions.</param>
    public OnDemandBundleArchiveCache(
        NatsArtifactStore artifactStore,
        string cacheRootDirectory,
        NatsCapabilityRegistry? capabilityRegistry = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(artifactStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRootDirectory);

        _artifactStore = artifactStore;
        _cacheRootDirectory = Path.GetFullPath(cacheRootDirectory);
        CapabilityRegistry = capabilityRegistry;
        _timeProvider = timeProvider ?? TimeProvider.System;
        Directory.CreateDirectory(_cacheRootDirectory);
    }

    /// <summary>Gets the optional capability registry associated with this cache.</summary>
    public NatsCapabilityRegistry? CapabilityRegistry { get; }

    /// <summary>Gets or sets the maximum number of extracted bundles retained in the local cache.</summary>
    public int MaxCachedBundles { get; set; } = DefaultMaxCachedBundles;

    /// <summary>Gets or sets the maximum total size in bytes retained across all cached bundles.</summary>
    public long MaxTotalCachedBytes { get; set; } = DefaultMaxTotalCachedBytes;

    /// <summary>Gets or sets the maximum idle TTL before a cached bundle is considered expired and eligible for eviction.</summary>
    public TimeSpan EntryTtl { get; set; } = DefaultEntryTtl;

    /// <summary>
    /// Checks whether the archive identified by <paramref name="sha256Hex"/> is already extracted and unexpired in the local cache.
    /// </summary>
    /// <param name="sha256Hex">64-character hexadecimal SHA-256 digest.</param>
    /// <returns><see langword="true"/> when the archive extraction marker exists and has not expired; otherwise <see langword="false"/>.</returns>
    public bool IsCached(string sha256Hex)
    {
        string normalized = ValidateAndNormalizeSha256(sha256Hex);
        string markerPath = GetMarkerPath(normalized);
        if (!File.Exists(markerPath))
        {
            return false;
        }

        return !IsExpired(normalized, markerPath, _timeProvider.GetUtcNow());
    }

    /// <summary>
    /// Ensures the zip archive identified by <paramref name="sha256Hex"/> is downloaded, integrity-verified,
    /// safely extracted into the local cache, and returns its extracted directory path.
    /// </summary>
    /// <param name="sha256Hex">64-character hexadecimal SHA-256 digest.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The absolute path to the extracted archive directory.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="sha256Hex"/> is not a valid 64-character hex digest.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the archive does not exist in <see cref="NatsArtifactStore"/>.</exception>
    /// <exception cref="InvalidDataException">Thrown when an archive entry attempts path traversal, contains a symlink, or fails post-extract SHA-256 manifest verification.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the archive contains duplicate or case-colliding normalized paths.</exception>
    public async Task<string> EnsureArchiveExtractedAsync(string sha256Hex, CancellationToken ct = default)
    {
        string normalized = ValidateAndNormalizeSha256(sha256Hex);
        string targetDirectory = GetTargetDirectory(normalized);
        string markerPath = Path.Combine(targetDirectory, ExtractedMarkerFileName);

        if (TryTouchIfValidCacheHit(normalized, markerPath))
        {
            return targetDirectory;
        }

        SemaphoreSlim gate = _downloadGates[GetStripeIndex(normalized)];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryTouchIfValidCacheHit(normalized, markerPath))
            {
                return targetDirectory;
            }

            if (Directory.Exists(targetDirectory))
            {
                TryDeleteDirectory(targetDirectory);
                _entryStates.TryRemove(normalized, out _);
            }

            long extractedBytes = await DownloadAndExtractAtomicallyAsync(normalized, targetDirectory, ct)
                .ConfigureAwait(false);
            _entryStates[normalized] = new CacheEntryState(extractedBytes, _timeProvider.GetUtcNow());
        }
        finally
        {
            gate.Release();
        }

        _ = await EvictExpiredAndOverflowAsync(protectedHash: normalized, ct).ConfigureAwait(false);
        return targetDirectory;
    }

    /// <summary>
    /// Lists the SHA-256 digests of all extracted, unexpired archives currently present in the local cache.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A sorted list of lowercase 64-character SHA-256 hex digests.</returns>
    public Task<IReadOnlyList<string>> GetCachedHashesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (!Directory.Exists(_cacheRootDirectory))
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<string> hashes = [];
        foreach (string directory in Directory.EnumerateDirectories(_cacheRootDirectory))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(directory);
            string markerPath = Path.Combine(directory, ExtractedMarkerFileName);
            if (!IsValidSha256Hex(name) || !File.Exists(markerPath))
            {
                continue;
            }

            string normalized = name.ToLowerInvariant();
            if (!IsExpired(normalized, markerPath, now))
            {
                hashes.Add(normalized);
            }
        }

        hashes.Sort(StringComparer.Ordinal);
        return Task.FromResult<IReadOnlyList<string>>(hashes);
    }

    /// <summary>
    /// Evicts expired bundles and least-recently-used entries exceeding configured count or byte bounds.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of cached bundle directories removed.</returns>
    public Task<int> EvictExpiredAndOverflowAsync(CancellationToken ct = default) =>
        EvictExpiredAndOverflowAsync(protectedHash: null, ct);

    private async Task<int> EvictExpiredAndOverflowAsync(string? protectedHash, CancellationToken ct)
    {
        await _evictionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_cacheRootDirectory))
            {
                return 0;
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<CacheSnapshotEntry> entries = SnapshotCacheEntries(now, ct);
            int evicted = RemoveExpiredEntries(entries, protectedHash, now);
            evicted += RemoveOverflowEntries(entries, protectedHash);
            return evicted;
        }
        finally
        {
            _evictionGate.Release();
        }
    }

    private List<CacheSnapshotEntry> SnapshotCacheEntries(DateTimeOffset now, CancellationToken ct)
    {
        List<CacheSnapshotEntry> entries = [];
        foreach (string directory in Directory.EnumerateDirectories(_cacheRootDirectory))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(directory);
            if (!IsValidSha256Hex(name))
            {
                continue;
            }

            string normalized = name.ToLowerInvariant();
            string markerPath = Path.Combine(directory, ExtractedMarkerFileName);
            if (!File.Exists(markerPath))
            {
                continue;
            }

            CacheEntryState state = _entryStates.GetOrAdd(
                normalized,
                _ => new CacheEntryState(ComputeDirectorySizeBytes(directory), GetMarkerLastWriteUtc(markerPath, now)));
            entries.Add(new CacheSnapshotEntry(normalized, directory, state.SizeBytes, state.LastAccessedUtc));
        }

        return entries;
    }

    private int RemoveExpiredEntries(List<CacheSnapshotEntry> entries, string? protectedHash, DateTimeOffset now)
    {
        int evicted = 0;
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            CacheSnapshotEntry entry = entries[i];
            if (string.Equals(entry.Hash, protectedHash, StringComparison.Ordinal))
            {
                continue;
            }

            if (now - entry.LastAccessedUtc > EntryTtl)
            {
                TryDeleteDirectory(entry.Directory);
                _entryStates.TryRemove(entry.Hash, out _);
                entries.RemoveAt(i);
                evicted++;
            }
        }

        return evicted;
    }

    private int RemoveOverflowEntries(List<CacheSnapshotEntry> entries, string? protectedHash)
    {
        int maxCount = Math.Max(0, MaxCachedBundles);
        long maxBytes = Math.Max(0L, MaxTotalCachedBytes);
        long totalBytes = 0;
        foreach (CacheSnapshotEntry entry in entries)
        {
            totalBytes += entry.SizeBytes;
        }

        if (entries.Count <= maxCount && totalBytes <= maxBytes)
        {
            return 0;
        }

        entries.Sort(static (a, b) =>
        {
            int timeCmp = a.LastAccessedUtc.CompareTo(b.LastAccessedUtc);
            return timeCmp != 0 ? timeCmp : string.CompareOrdinal(a.Hash, b.Hash);
        });

        int evicted = 0;
        for (int i = 0; i < entries.Count && (entries.Count - evicted > maxCount || totalBytes > maxBytes); i++)
        {
            CacheSnapshotEntry candidate = entries[i];
            if (string.Equals(candidate.Hash, protectedHash, StringComparison.Ordinal))
            {
                continue;
            }

            TryDeleteDirectory(candidate.Directory);
            _entryStates.TryRemove(candidate.Hash, out _);
            totalBytes -= candidate.SizeBytes;
            evicted++;
        }

        return evicted;
    }

    private bool TryTouchIfValidCacheHit(string normalized, string markerPath)
    {
        if (!File.Exists(markerPath))
        {
            return false;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (IsExpired(normalized, markerPath, now))
        {
            return false;
        }

        _entryStates.AddOrUpdate(
            normalized,
            _ => new CacheEntryState(ComputeDirectorySizeBytes(GetTargetDirectory(normalized)), now),
            (_, existing) => existing with { LastAccessedUtc = now });
        return true;
    }

    private bool IsExpired(string normalized, string markerPath, DateTimeOffset now)
    {
        DateTimeOffset lastAccessed = _entryStates.TryGetValue(normalized, out CacheEntryState state)
            ? state.LastAccessedUtc
            : GetMarkerLastWriteUtc(markerPath, now);
        return now - lastAccessed > EntryTtl;
    }

    private async Task<long> DownloadAndExtractAtomicallyAsync(
        string sha256Hex,
        string targetDirectory,
        CancellationToken ct)
    {
        string stagingRoot = Path.Combine(_cacheRootDirectory, StagingDirectoryName);
        Directory.CreateDirectory(stagingRoot);

        string stagingDirectory = Path.Combine(stagingRoot, $"{sha256Hex}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDirectory);
        string stagingZipPath = Path.Combine(stagingRoot, $"{sha256Hex}-{Guid.NewGuid():N}.zip");

        try
        {
            FileStream zipWrite = new(
                stagingZipPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);
            await using (zipWrite.ConfigureAwait(false))
            {
                bool found = await _artifactStore
                    .DownloadArchiveStreamAsync(sha256Hex, zipWrite, maxSizeBytes: null, ct)
                    .ConfigureAwait(false);
                if (!found)
                {
                    throw new FileNotFoundException(
                        $"Bundle archive '{sha256Hex}' was not found in artifact store.",
                        sha256Hex);
                }

                zipWrite.Position = 0;
                (Dictionary<string, string> manifest, long totalBytes) =
                    await ExtractZipSafelyAsync(zipWrite, stagingDirectory, ct).ConfigureAwait(false);
                await VerifyExtractedManifestAsync(stagingDirectory, manifest, ct).ConfigureAwait(false);
                await File.WriteAllTextAsync(
                    Path.Combine(stagingDirectory, ExtractedMarkerFileName),
                    FormatMarkerContent(sha256Hex, manifest),
                    ct).ConfigureAwait(false);

                CommitStagingDirectory(stagingDirectory, targetDirectory);
                return totalBytes;
            }
        }
        catch
        {
            TryDeleteDirectory(stagingDirectory);
            throw;
        }
        finally
        {
            TryDeleteFile(stagingZipPath);
        }
    }

    private static async Task<(Dictionary<string, string> Manifest, long TotalBytes)> ExtractZipSafelyAsync(
        Stream archiveStream,
        string stagingDirectory,
        CancellationToken ct)
    {
        string stagingFullPath = Path.GetFullPath(stagingDirectory);
        string stagingPrefix = stagingFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? stagingFullPath
            : string.Concat(stagingFullPath, Path.DirectorySeparatorChar);
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        ZipArchive archive = new(archiveStream, ZipArchiveMode.Read, leaveOpen: true);
        await using (archive.ConfigureAwait(false))
        {
            ValidateNoCaseInsensitiveCollisions(archive);

            Dictionary<string, string> manifest = new(StringComparer.Ordinal);
            long totalBytes = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                (string? relativeKey, string? fileSha256, long writtenBytes) =
                    await ExtractEntrySafelyAsync(entry, stagingFullPath, stagingPrefix, pathComparison, ct)
                        .ConfigureAwait(false);
                if (relativeKey is not null && fileSha256 is not null)
                {
                    manifest[relativeKey] = fileSha256;
                    totalBytes += writtenBytes;
                }
            }

            return (manifest, totalBytes);
        }
    }

    private static void ValidateNoCaseInsensitiveCollisions(ZipArchive archive)
    {
        HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ValidateEntrySafety(entry);
            string normalized = NormalizeEntryKey(entry.FullName);
            if (!seenPaths.Add(normalized))
            {
                throw new InvalidOperationException(
                    $"Archive contains duplicate or case-colliding path '{entry.FullName}' (normalized: '{normalized}').");
            }
        }
    }

    private static async Task<(string? RelativeKey, string? Sha256Hex, long BytesWritten)> ExtractEntrySafelyAsync(
        ZipArchiveEntry entry,
        string stagingFullPath,
        string stagingPrefix,
        StringComparison pathComparison,
        CancellationToken ct)
    {
        string normalizedEntryName = entry.FullName.Replace('\\', '/');
        bool isDirectory = normalizedEntryName.EndsWith('/');
        string relativePath = normalizedEntryName.Replace('/', Path.DirectorySeparatorChar);
        string destinationPath = Path.GetFullPath(Path.Combine(stagingFullPath, relativePath));

        if (!destinationPath.StartsWith(stagingPrefix, pathComparison)
            && !string.Equals(destinationPath, stagingFullPath, pathComparison))
        {
            throw new InvalidDataException(
                $"Archive entry '{entry.FullName}' escapes extraction directory (zip-slip rejected).");
        }

        if (isDirectory)
        {
            Directory.CreateDirectory(destinationPath);
            return (null, null, 0L);
        }

        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        (string sha256Hex, long bytesWritten) = await CopyAndHashEntryAsync(entry, destinationPath, ct)
            .ConfigureAwait(false);
        return (NormalizeEntryKey(entry.FullName), sha256Hex, bytesWritten);
    }

    private static async Task<(string Sha256Hex, long BytesWritten)> CopyAndHashEntryAsync(
        ZipArchiveEntry entry,
        string destinationPath,
        CancellationToken ct)
    {
        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        long totalBytes = 0;

        try
        {
            Stream source = await entry.OpenAsync(ct).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                FileStream destination = new(
                    destinationPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true);
                await using (destination.ConfigureAwait(false))
                {
                    int read;
                    while ((read = await source.ReadAsync(buffer.AsMemory(0, 81920), ct).ConfigureAwait(false)) > 0)
                    {
                        hasher.AppendData(buffer.AsSpan(0, read));
                        await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        totalBytes += read;
                    }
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

    private static async Task VerifyExtractedManifestAsync(
        string stagingDirectory,
        Dictionary<string, string> expectedManifest,
        CancellationToken ct)
    {
        string stagingFullPath = Path.GetFullPath(stagingDirectory);
        int seenFiles = 0;

        foreach (string filePath in Directory.EnumerateFiles(stagingFullPath, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            string relativeKey = Path.GetRelativePath(stagingFullPath, filePath).Replace('\\', '/');
            if (!expectedManifest.TryGetValue(relativeKey, out string? expectedSha256))
            {
                throw new InvalidDataException($"Unexpected file '{relativeKey}' found in extracted bundle.");
            }

            FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
            string actualSha256;
            await using (stream.ConfigureAwait(false))
            {
                byte[] digest = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
                actualSha256 = Convert.ToHexStringLower(digest);
            }

            if (!string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Post-extract SHA-256 verification failed for '{relativeKey}': " +
                    $"expected '{expectedSha256}', got '{actualSha256}'.");
            }

            seenFiles++;
        }

        if (seenFiles != expectedManifest.Count)
        {
            throw new InvalidDataException(
                $"Post-extract manifest file count mismatch: expected {expectedManifest.Count}, found {seenFiles}.");
        }
    }

    private static string FormatMarkerContent(string bundleSha256, Dictionary<string, string> manifest)
    {
        List<string> lines = new(manifest.Count + 1) { bundleSha256 };
        foreach (KeyValuePair<string, string> entry in manifest.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            lines.Add($"{entry.Value}  {entry.Key}");
        }

        return string.Join('\n', lines);
    }

    private static void ValidateEntrySafety(ZipArchiveEntry entry)
    {
        string rawName = entry.FullName;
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
            if (!segment.IsEmpty && segment.Equals("..", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Archive entry '{rawName}' contains a parent-directory segment (rejected).");
            }
        }

        int unixFileType = (entry.ExternalAttributes >> 16) & UnixFileTypeMask;
        if (unixFileType == UnixSymlinkFileType)
        {
            throw new InvalidDataException($"Archive entry '{rawName}' is a symbolic link (rejected).");
        }
    }

    private static string NormalizeEntryKey(string rawName) =>
        rawName.Replace('\\', '/').TrimEnd('/');

    private static long ComputeDirectorySizeBytes(string directory)
    {
        long total = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                total += new FileInfo(file).Length;
            }
        }
        catch (IOException)
        {
            return 0L;
        }
        catch (UnauthorizedAccessException)
        {
            return 0L;
        }

        return total;
    }

    private static DateTimeOffset GetMarkerLastWriteUtc(string markerPath, DateTimeOffset fallback)
    {
        try
        {
            return new DateTimeOffset(File.GetLastWriteTimeUtc(markerPath), TimeSpan.Zero);
        }
        catch (IOException)
        {
            return fallback;
        }
    }

    private static void CommitStagingDirectory(string stagingDirectory, string targetDirectory)
    {
        if (File.Exists(Path.Combine(targetDirectory, ExtractedMarkerFileName)))
        {
            TryDeleteDirectory(stagingDirectory);
            return;
        }

        if (Directory.Exists(targetDirectory))
        {
            TryDeleteDirectory(targetDirectory);
        }

        try
        {
            Directory.Move(stagingDirectory, targetDirectory);
        }
        catch (IOException) when (File.Exists(Path.Combine(targetDirectory, ExtractedMarkerFileName)))
        {
            TryDeleteDirectory(stagingDirectory);
        }
    }

    private static string ValidateAndNormalizeSha256(string sha256Hex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256Hex);
        if (!IsValidSha256Hex(sha256Hex))
        {
            throw new ArgumentException(
                "Expected a 64-character hexadecimal SHA-256 digest.",
                nameof(sha256Hex));
        }

        return sha256Hex.ToLowerInvariant();
    }

    private static bool IsValidSha256Hex(string value)
    {
        if (value.Length != Sha256HexLength)
        {
            return false;
        }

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

    private string GetTargetDirectory(string normalizedSha256) =>
        Path.Combine(_cacheRootDirectory, normalizedSha256);

    private string GetMarkerPath(string normalizedSha256) =>
        Path.Combine(_cacheRootDirectory, normalizedSha256, ExtractedMarkerFileName);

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
            // Best-effort cleanup of staging directory.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of staging directory.
        }
    }

    private static SemaphoreSlim[] CreateStripedGates()
    {
        SemaphoreSlim[] gates = new SemaphoreSlim[StripeCount];
        for (int i = 0; i < gates.Length; i++)
        {
            gates[i] = new SemaphoreSlim(1, 1);
        }

        return gates;
    }

    private static int GetStripeIndex(string normalizedSha256)
    {
        uint hash = 2166136261u;
        for (int i = 0; i < normalizedSha256.Length; i++)
        {
            hash = (hash ^ normalizedSha256[i]) * 16777619u;
        }

        return (int)(hash & StripeMask);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Releases internal synchronization handles owned by this cache instance.</summary>
    public void Dispose()
    {
        _evictionGate.Dispose();
        foreach (SemaphoreSlim gate in _downloadGates)
        {
            gate.Dispose();
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private readonly record struct CacheEntryState(long SizeBytes, DateTimeOffset LastAccessedUtc);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private readonly record struct CacheSnapshotEntry(
        string Hash,
        string Directory,
        long SizeBytes,
        DateTimeOffset LastAccessedUtc);
}
