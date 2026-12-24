using System.Collections.Concurrent;
using System.IO.Compression;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Storage;

namespace AgentSdk.Worker;

/// <summary>
/// Content-addressed local cache pulling and extracting SHA-256 verified zip bundle archives
/// on demand from <see cref="NatsArtifactStore"/> with strict zip-slip and symlink rejection.
/// </summary>
public sealed class OnDemandBundleArchiveCache
{
    private const int Sha256HexLength = 64;
    private const string ExtractedMarkerFileName = ".extracted";
    private const string StagingDirectoryName = ".staging";
    private const int UnixFileTypeMask = 0xF000;
    private const int UnixSymlinkFileType = 0xA000;

    private readonly NatsArtifactStore _artifactStore;
    private readonly string _cacheRootDirectory;
    private readonly NatsCapabilityRegistry? _capabilityRegistry;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _downloadGates = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of <see cref="OnDemandBundleArchiveCache"/>.
    /// </summary>
    /// <param name="artifactStore">Artifact store providing SHA-256 verified archive bytes.</param>
    /// <param name="cacheRootDirectory">Local directory where extracted archives are cached by digest.</param>
    /// <param name="capabilityRegistry">Optional watchable capability registry associated with the cache.</param>
    public OnDemandBundleArchiveCache(
        NatsArtifactStore artifactStore,
        string cacheRootDirectory,
        NatsCapabilityRegistry? capabilityRegistry = null)
    {
        ArgumentNullException.ThrowIfNull(artifactStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRootDirectory);

        _artifactStore = artifactStore;
        _cacheRootDirectory = Path.GetFullPath(cacheRootDirectory);
        _capabilityRegistry = capabilityRegistry;
        Directory.CreateDirectory(_cacheRootDirectory);
    }

    /// <summary>Gets the optional capability registry associated with this cache.</summary>
    public NatsCapabilityRegistry? CapabilityRegistry => _capabilityRegistry;

    /// <summary>
    /// Checks whether the archive identified by <paramref name="sha256Hex"/> is already extracted in the local cache.
    /// </summary>
    /// <param name="sha256Hex">64-character hexadecimal SHA-256 digest.</param>
    /// <returns><see langword="true"/> when the archive extraction marker exists; otherwise <see langword="false"/>.</returns>
    public bool IsCached(string sha256Hex)
    {
        string normalized = ValidateAndNormalizeSha256(sha256Hex);
        return File.Exists(GetMarkerPath(normalized));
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
    /// <exception cref="InvalidDataException">Thrown when an archive entry attempts path traversal or contains a symlink.</exception>
    public async Task<string> EnsureArchiveExtractedAsync(string sha256Hex, CancellationToken ct = default)
    {
        string normalized = ValidateAndNormalizeSha256(sha256Hex);
        string targetDirectory = GetTargetDirectory(normalized);
        if (File.Exists(Path.Combine(targetDirectory, ExtractedMarkerFileName)))
        {
            return targetDirectory;
        }

        SemaphoreSlim gate = _downloadGates.GetOrAdd(normalized, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(Path.Combine(targetDirectory, ExtractedMarkerFileName)))
            {
                return targetDirectory;
            }

            byte[] archiveBytes = await _artifactStore.GetArchiveAsync(normalized, ct).ConfigureAwait(false)
                ?? throw new FileNotFoundException(
                    $"Bundle archive '{normalized}' was not found in artifact store.",
                    normalized);

            await ExtractAtomicallyAsync(archiveBytes, normalized, targetDirectory, ct).ConfigureAwait(false);
            return targetDirectory;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Lists the SHA-256 digests of all extracted archives currently present in the local cache.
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

        List<string> hashes = [];
        foreach (string directory in Directory.EnumerateDirectories(_cacheRootDirectory))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(directory);
            if (IsValidSha256Hex(name) && File.Exists(Path.Combine(directory, ExtractedMarkerFileName)))
            {
                hashes.Add(name.ToLowerInvariant());
            }
        }

        hashes.Sort(StringComparer.Ordinal);
        return Task.FromResult<IReadOnlyList<string>>(hashes);
    }

    private async Task ExtractAtomicallyAsync(
        byte[] archiveBytes,
        string sha256Hex,
        string targetDirectory,
        CancellationToken ct)
    {
        string stagingRoot = Path.Combine(_cacheRootDirectory, StagingDirectoryName);
        Directory.CreateDirectory(stagingRoot);

        string stagingDirectory = Path.Combine(stagingRoot, $"{sha256Hex}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDirectory);

        try
        {
            await ExtractZipSafelyAsync(archiveBytes, stagingDirectory, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(
                Path.Combine(stagingDirectory, ExtractedMarkerFileName),
                sha256Hex,
                ct).ConfigureAwait(false);

            CommitStagingDirectory(stagingDirectory, targetDirectory);
        }
        catch
        {
            TryDeleteDirectory(stagingDirectory);
            throw;
        }
    }

    private static async Task ExtractZipSafelyAsync(byte[] archiveBytes, string stagingDirectory, CancellationToken ct)
    {
        string stagingFullPath = Path.GetFullPath(stagingDirectory);
        string stagingPrefix = stagingFullPath.EndsWith(Path.DirectorySeparatorChar)
            ? stagingFullPath
            : string.Concat(stagingFullPath, Path.DirectorySeparatorChar);
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        using MemoryStream memory = new(archiveBytes, writable: false);
        using ZipArchive archive = new(memory, ZipArchiveMode.Read, leaveOpen: false);

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            await ExtractEntrySafelyAsync(entry, stagingFullPath, stagingPrefix, pathComparison, ct)
                .ConfigureAwait(false);
        }
    }

    private static async Task ExtractEntrySafelyAsync(
        ZipArchiveEntry entry,
        string stagingFullPath,
        string stagingPrefix,
        StringComparison pathComparison,
        CancellationToken ct)
    {
        ValidateEntrySafety(entry);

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
            return;
        }

        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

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
                await source.CopyToAsync(destination, ct).ConfigureAwait(false);
            }
        }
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

        string[] segments = rawName.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
        {
            if (string.Equals(segment, "..", StringComparison.Ordinal))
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
}
