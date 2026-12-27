using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Security;

namespace AgentSdk.Hosting.Processes.Git;

/// <summary>
/// Deterministic Gear rolling-hash (content-defined chunking) workspace chunker producing SHA-256
/// chunk digests, POSIX nanosecond mtime metadata, pre-snapshot URL/secret scanning via
/// <see cref="SecretRedactor"/>, and post-restore manifest verification.
/// </summary>
public sealed class ContentDefinedWorkspaceChunker
{
    /// <summary>Default minimum chunk size in bytes (4 KiB).</summary>
    public const int DefaultMinChunkSize = 4 * 1024;

    /// <summary>Default target average chunk size in bytes (16 KiB).</summary>
    public const int DefaultTargetAvgChunkSize = 16 * 1024;

    /// <summary>Default maximum chunk size in bytes (64 KiB).</summary>
    public const int DefaultMaxChunkSize = 64 * 1024;

    private const long NanosecondsPerTick = 100L;
    private const int BinaryProbeLength = 8192;
    private static readonly ulong[] s_gearTable = BuildDeterministicGearTable();

    private readonly int _minChunkSize;
    private readonly int _maxChunkSize;
    private readonly ulong _splitMask;

    /// <summary>
    /// Initializes a new instance of <see cref="ContentDefinedWorkspaceChunker"/>.
    /// </summary>
    /// <param name="minChunkSize">Minimum chunk size in bytes (<c>&gt; 0</c>).</param>
    /// <param name="targetAvgChunkSize">Target average chunk size in bytes (<c>&gt;= minChunkSize</c>).</param>
    /// <param name="maxChunkSize">Maximum chunk size in bytes (<c>&gt;= targetAvgChunkSize</c>).</param>
    public ContentDefinedWorkspaceChunker(
        int minChunkSize = DefaultMinChunkSize,
        int targetAvgChunkSize = DefaultTargetAvgChunkSize,
        int maxChunkSize = DefaultMaxChunkSize)
    {
        if (minChunkSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minChunkSize), minChunkSize, "Minimum chunk size must be positive.");
        }

        if (targetAvgChunkSize < minChunkSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetAvgChunkSize),
                targetAvgChunkSize,
                "Target average chunk size must be >= minChunkSize.");
        }

        if (maxChunkSize < targetAvgChunkSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxChunkSize),
                maxChunkSize,
                "Maximum chunk size must be >= targetAvgChunkSize.");
        }

        _minChunkSize = minChunkSize;
        _maxChunkSize = maxChunkSize;
        _splitMask = ComputeSplitMask(targetAvgChunkSize);
    }

    /// <summary>
    /// Splits <paramref name="data"/> into deterministic content-defined chunks with SHA-256 hashes.
    /// </summary>
    /// <param name="data">Input byte sequence to chunk.</param>
    /// <returns>Ordered chunk descriptors covering all bytes of <paramref name="data"/>.</returns>
    public IReadOnlyList<ChunkDescriptor> ChunkBytes(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return [];
        }

        List<ChunkDescriptor> chunks = [];
        int offset = 0;

        Span<byte> hashBuffer = stackalloc byte[SHA256.HashSizeInBytes];
        while (offset < data.Length)
        {
            int remaining = data.Length - offset;
            int length = FindChunkBoundary(data.Slice(offset, Math.Min(remaining, _maxChunkSize)));
            ReadOnlySpan<byte> slice = data.Slice(offset, length);
            SHA256.HashData(slice, hashBuffer);
            string sha256 = Convert.ToHexStringLower(hashBuffer);
            chunks.Add(new ChunkDescriptor(offset, length, sha256));
            offset += length;
        }

        return chunks;
    }

    /// <summary>
    /// Chunks a single regular file and captures its SHA-256 digest and POSIX nanosecond mtime.
    /// </summary>
    /// <param name="filePath">Path to the file to chunk.</param>
    /// <param name="relativePath">Manifest-relative path recorded for the file.</param>
    public FileChunkManifest ChunkFile(string filePath, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ThrowIfReparsePoint(filePath);

        byte[] data = File.ReadAllBytes(filePath);
        long mtimeNs = GetMtimeUnixNanoseconds(filePath);
        IReadOnlyList<ChunkDescriptor> chunks = ChunkBytes(data);
        Span<byte> fileHash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(data, fileHash);
        string fileSha256 = Convert.ToHexStringLower(fileHash);

        return new FileChunkManifest(
            RelativePath: NormalizeRelativePath(relativePath),
            TotalBytes: data.LongLength,
            FileSha256: fileSha256,
            MtimeUnixNanoseconds: mtimeNs,
            Chunks: chunks);
    }

    /// <summary>
    /// Scans all regular files under <paramref name="rootDirectory"/> for embedded URL credentials
    /// and secret tokens using <see cref="SecretRedactor"/>.
    /// </summary>
    /// <param name="rootDirectory">Workspace directory to scan.</param>
    /// <returns>Detected secret findings containing only redacted previews.</returns>
    public static IReadOnlyList<SecretScanFinding> ScanForSecrets(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ThrowIfReparsePoint(rootDirectory);

        List<SecretScanFinding> findings = [];
        foreach (string filePath in EnumerateRegularFilesSorted(rootDirectory))
        {
            string relativePath = NormalizeRelativePath(Path.GetRelativePath(rootDirectory, filePath));
            ScanSingleFileForSecrets(filePath, relativePath, findings);
        }

        return findings;
    }

    /// <summary>
    /// Builds a deterministic <see cref="WorkspaceManifest"/> for <paramref name="rootDirectory"/>,
    /// performing pre-snapshot URL-secret scanning first unless <paramref name="failOnSecrets"/> is false.
    /// </summary>
    /// <param name="rootDirectory">Workspace directory to snapshot.</param>
    /// <param name="failOnSecrets">When true, throws <see cref="InvalidOperationException"/> if any secret is detected.</param>
    public WorkspaceManifest CreateManifest(string rootDirectory, bool failOnSecrets = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        ThrowIfReparsePoint(rootDirectory);

        List<SecretScanFinding> secretFindings = [];
        List<FileChunkManifest> files = [];
        Span<byte> fileHash = stackalloc byte[SHA256.HashSizeInBytes];

        // Single directory walk and single file read pass for both secret scanning and chunking.
        foreach (string filePath in EnumerateRegularFilesSorted(rootDirectory))
        {
            string relativePath = NormalizeRelativePath(Path.GetRelativePath(rootDirectory, filePath));
            byte[] data = File.ReadAllBytes(filePath);
            ScanBytesForSecrets(data, relativePath, secretFindings);

            if (failOnSecrets && secretFindings.Count > 0)
            {
                SecretScanFinding first = secretFindings[0];
                throw new InvalidOperationException(
                    $"Pre-snapshot secret scan detected {secretFindings.Count} potential secret(s) " +
                    $"(first at '{first.RelativePath}:{first.LineNumber}': {first.RedactedPreview}).");
            }

            long mtimeNs = GetMtimeUnixNanoseconds(filePath);
            IReadOnlyList<ChunkDescriptor> chunks = ChunkBytes(data);
            SHA256.HashData(data, fileHash);
            files.Add(new FileChunkManifest(
                RelativePath: relativePath,
                TotalBytes: data.LongLength,
                FileSha256: Convert.ToHexStringLower(fileHash),
                MtimeUnixNanoseconds: mtimeNs,
                Chunks: chunks));
        }

        return new WorkspaceManifest(files, secretFindings);
    }

    /// <summary>
    /// Verifies a restored workspace directory against an expected <see cref="WorkspaceManifest"/>,
    /// checking symlinks, missing/unexpected files, sizes, file SHA-256 digests, chunk manifests,
    /// and optionally POSIX nanosecond modification times.
    /// </summary>
    /// <param name="restoredDirectory">Directory containing restored files.</param>
    /// <param name="expectedManifest">Expected workspace manifest captured prior to snapshot.</param>
    /// <param name="verifyMtime">When true, compares POSIX nanosecond mtimes against the manifest.</param>
    /// <param name="mtimeTolerance">Optional permitted clock tolerance when verifying mtimes.</param>
    public ManifestVerificationResult VerifyRestoredWorkspace(
        string restoredDirectory,
        WorkspaceManifest expectedManifest,
        bool verifyMtime = true,
        TimeSpan? mtimeTolerance = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(restoredDirectory);
        ArgumentNullException.ThrowIfNull(expectedManifest);

        List<VerificationIssue> issues = [];
        if (IsReparsePoint(restoredDirectory))
        {
            issues.Add(new VerificationIssue(string.Empty, VerificationIssueKind.SymlinkRejected, "Root directory is a symlink or reparse point."));
            return new ManifestVerificationResult(IsValid: false, issues);
        }

        long toleranceNs = mtimeTolerance is { } tol ? tol.Ticks * NanosecondsPerTick : 0L;
        HashSet<string> expectedPaths = new(StringComparer.Ordinal);

        foreach (FileChunkManifest expectedFile in expectedManifest.Files)
        {
            expectedPaths.Add(expectedFile.RelativePath);
            VerifyExpectedFile(restoredDirectory, expectedFile, verifyMtime, toleranceNs, issues);
        }

        foreach (string diskFile in EnumerateRegularFilesSorted(restoredDirectory))
        {
            string rel = NormalizeRelativePath(Path.GetRelativePath(restoredDirectory, diskFile));
            if (!expectedPaths.Contains(rel))
            {
                issues.Add(new VerificationIssue(rel, VerificationIssueKind.UnexpectedFile, "File is not present in expected manifest."));
            }
        }

        return new ManifestVerificationResult(issues.Count == 0, issues);
    }

    /// <summary>Captures a file's UTC modification time as Unix epoch nanoseconds (100 ns precision).</summary>
    /// <param name="filePath">Path to the file.</param>
    public static long GetMtimeUnixNanoseconds(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        DateTime utc = File.GetLastWriteTimeUtc(filePath);
        return (utc.Ticks - DateTime.UnixEpoch.Ticks) * NanosecondsPerTick;
    }

    /// <summary>Applies a Unix epoch nanosecond modification time to <paramref name="filePath"/>.</summary>
    /// <param name="filePath">Path to the file.</param>
    /// <param name="mtimeUnixNanoseconds">Target timestamp in nanoseconds since the Unix epoch.</param>
    public static void ApplyMtimeNanoseconds(string filePath, long mtimeUnixNanoseconds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        long ticks = DateTime.UnixEpoch.Ticks + (mtimeUnixNanoseconds / NanosecondsPerTick);
        DateTime utc = new(ticks, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(filePath, utc);
    }

    private int FindChunkBoundary(ReadOnlySpan<byte> window)
    {
        if (window.Length <= _minChunkSize)
        {
            return window.Length;
        }

        ulong hash = 0;
        for (int i = 0; i < window.Length; i++)
        {
            hash = (hash << 1) + s_gearTable[window[i]];
            if (i + 1 >= _minChunkSize && (hash & _splitMask) == 0)
            {
                return i + 1;
            }
        }

        return window.Length;
    }

    private void VerifyExpectedFile(
        string restoredDirectory,
        FileChunkManifest expectedFile,
        bool verifyMtime,
        long toleranceNs,
        List<VerificationIssue> issues)
    {
        string fullPath = Path.Combine(restoredDirectory, expectedFile.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(fullPath))
        {
            issues.Add(new VerificationIssue(expectedFile.RelativePath, VerificationIssueKind.MissingFile, "Expected file is missing."));
            return;
        }

        if (IsReparsePoint(fullPath))
        {
            issues.Add(new VerificationIssue(expectedFile.RelativePath, VerificationIssueKind.SymlinkRejected, "Restored entry is a symlink or reparse point."));
            return;
        }

        FileChunkManifest actual = ChunkFile(fullPath, expectedFile.RelativePath);
        if (actual.TotalBytes != expectedFile.TotalBytes)
        {
            issues.Add(new VerificationIssue(
                expectedFile.RelativePath,
                VerificationIssueKind.SizeMismatch,
                $"Expected {expectedFile.TotalBytes} bytes, found {actual.TotalBytes}."));
        }

        if (!string.Equals(actual.FileSha256, expectedFile.FileSha256, StringComparison.Ordinal))
        {
            issues.Add(new VerificationIssue(
                expectedFile.RelativePath,
                VerificationIssueKind.ContentHashMismatch,
                $"Expected SHA-256 {expectedFile.FileSha256}, found {actual.FileSha256}."));
        }
        else if (!ChunkListsEqual(actual.Chunks, expectedFile.Chunks))
        {
            issues.Add(new VerificationIssue(
                expectedFile.RelativePath,
                VerificationIssueKind.ChunkManifestMismatch,
                "Re-chunked descriptor sequence does not match manifest."));
        }

        if (verifyMtime && Math.Abs(actual.MtimeUnixNanoseconds - expectedFile.MtimeUnixNanoseconds) > toleranceNs)
        {
            issues.Add(new VerificationIssue(
                expectedFile.RelativePath,
                VerificationIssueKind.MtimeMismatch,
                $"Expected mtime {expectedFile.MtimeUnixNanoseconds} ns, found {actual.MtimeUnixNanoseconds} ns."));
        }
    }

    private static bool ChunkListsEqual(IReadOnlyList<ChunkDescriptor> left, IReadOnlyList<ChunkDescriptor> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i])
            {
                return false;
            }
        }

        return true;
    }

    private static void ScanSingleFileForSecrets(string filePath, string relativePath, List<SecretScanFinding> findings)
    {
        byte[] bytes = File.ReadAllBytes(filePath);
        ScanBytesForSecrets(bytes, relativePath, findings);
    }

    private static void ScanBytesForSecrets(ReadOnlySpan<byte> bytes, string relativePath, List<SecretScanFinding> findings)
    {
        string redactedPath = SecretRedactor.Redact(relativePath);
        if (!string.Equals(redactedPath, relativePath, StringComparison.Ordinal))
        {
            findings.Add(new SecretScanFinding(relativePath, LineNumber: 0, redactedPath));
        }

        if (LooksBinary(bytes))
        {
            return;
        }

        string text = Encoding.UTF8.GetString(bytes);
        // Fast path: skip per-line string allocations when the whole file contains no redactable secrets.
        if (ReferenceEquals(SecretRedactor.Redact(text), text))
        {
            return;
        }

        int lineNumber = 1;
        foreach (ReadOnlySpan<char> line in text.AsSpan().EnumerateLines())
        {
            string lineText = line.ToString();
            string redacted = SecretRedactor.Redact(lineText);
            if (!string.Equals(redacted, lineText, StringComparison.Ordinal))
            {
                string preview = redacted.Length > 120 ? redacted[..120] : redacted;
                findings.Add(new SecretScanFinding(relativePath, lineNumber, preview));
            }

            lineNumber++;
        }
    }

    private static bool LooksBinary(ReadOnlySpan<byte> bytes)
    {
        int probe = Math.Min(bytes.Length, BinaryProbeLength);
        return bytes[..probe].IndexOf((byte)0) >= 0;
    }

    private static List<string> EnumerateRegularFilesSorted(string rootDirectory)
    {
        List<string> results = [];
        Stack<string> pending = new();
        pending.Push(rootDirectory);

        while (pending.Count > 0)
        {
            string current = pending.Pop();
            foreach (string entry in Directory.EnumerateFileSystemEntries(current))
            {
                FileAttributes attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
                {
                    throw new InvalidOperationException($"Workspace entry '{entry}' is a symlink or reparse point.");
                }

                if ((attrs & FileAttributes.Directory) == FileAttributes.Directory)
                {
                    pending.Push(entry);
                }
                else
                {
                    results.Add(entry);
                }
            }
        }

        results.Sort(StringComparer.Ordinal);
        return results;
    }

    private static ulong[] BuildDeterministicGearTable()
    {
        ulong[] table = new ulong[256];
        ulong state = 0x9E3779B97F4A7C15UL;
        for (int i = 0; i < table.Length; i++)
        {
            state += 0x9E3779B97F4A7C15UL;
            ulong z = state;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            table[i] = z ^ (z >> 31);
        }

        return table;
    }

    private static ulong ComputeSplitMask(int targetAvgChunkSize)
    {
        int bits = 0;
        int value = targetAvgChunkSize;
        while (value > 1)
        {
            bits++;
            value >>= 1;
        }

        return bits >= 63 ? ulong.MaxValue : (1UL << bits) - 1UL;
    }

    private static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;

    private static void ThrowIfReparsePoint(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && IsReparsePoint(path))
        {
            throw new InvalidOperationException($"Workspace path '{path}' must not be a symlink or reparse point.");
        }
    }

    private static string NormalizeRelativePath(string relativePath) =>
        relativePath.Replace('\\', '/');

    /// <summary>Descriptor for a single content-defined file chunk.</summary>
    /// <param name="Offset">Zero-based byte offset within the parent file.</param>
    /// <param name="Length">Chunk byte length.</param>
    /// <param name="Sha256">Lowercase hex SHA-256 hash of the chunk bytes.</param>
    [StructLayout(LayoutKind.Auto)]
    public readonly record struct ChunkDescriptor(int Offset, int Length, string Sha256);

    /// <summary>Chunk manifest and POSIX nanosecond metadata for a single file.</summary>
    /// <param name="RelativePath">Normalized forward-slash relative file path.</param>
    /// <param name="TotalBytes">Total file size in bytes.</param>
    /// <param name="FileSha256">Lowercase hex SHA-256 hash of the entire file.</param>
    /// <param name="MtimeUnixNanoseconds">UTC modification time expressed in nanoseconds since the Unix epoch.</param>
    /// <param name="Chunks">Ordered content-defined chunks covering the file.</param>
    public sealed record FileChunkManifest(
        string RelativePath,
        long TotalBytes,
        string FileSha256,
        long MtimeUnixNanoseconds,
        IReadOnlyList<ChunkDescriptor> Chunks);

    /// <summary>Redacted finding emitted by pre-snapshot secret scanning.</summary>
    /// <param name="RelativePath">Normalized relative file path containing the finding.</param>
    /// <param name="LineNumber">1-based line number (<c>0</c> if matched in the path itself).</param>
    /// <param name="RedactedPreview">Redacted line or path preview with raw secret values removed.</param>
    public sealed record SecretScanFinding(string RelativePath, int LineNumber, string RedactedPreview);

    /// <summary>Complete manifest for a chunked workspace snapshot.</summary>
    /// <param name="Files">Ordered per-file chunk manifests.</param>
    /// <param name="SecretFindings">Any secret scan findings detected before snapshot creation.</param>
    public sealed record WorkspaceManifest(
        IReadOnlyList<FileChunkManifest> Files,
        IReadOnlyList<SecretScanFinding> SecretFindings);

    /// <summary>Classification of manifest verification failures after workspace restore.</summary>
    public enum VerificationIssueKind
    {
        /// <summary>An expected file from the manifest was missing.</summary>
        MissingFile = 0,

        /// <summary>An unexpected extra file was present in the restored directory.</summary>
        UnexpectedFile = 1,

        /// <summary>File size differed from the manifest.</summary>
        SizeMismatch = 2,

        /// <summary>Full-file SHA-256 digest differed from the manifest.</summary>
        ContentHashMismatch = 3,

        /// <summary>Re-chunked sequence differed from the manifest.</summary>
        ChunkManifestMismatch = 4,

        /// <summary>POSIX nanosecond mtime differed beyond tolerance.</summary>
        MtimeMismatch = 5,

        /// <summary>A symlink or reparse point was encountered and rejected.</summary>
        SymlinkRejected = 6,
    }

    /// <summary>Single verification mismatch discovered when validating a restored workspace.</summary>
    /// <param name="RelativePath">Relative file path associated with the issue.</param>
    /// <param name="Kind">Issue category.</param>
    /// <param name="Message">Human-readable mismatch detail.</param>
    public sealed record VerificationIssue(string RelativePath, VerificationIssueKind Kind, string Message);

    /// <summary>Outcome of verifying a restored workspace against its expected manifest.</summary>
    /// <param name="IsValid">True when zero verification issues were found.</param>
    /// <param name="Issues">Ordered list of discovered verification issues.</param>
    public sealed record ManifestVerificationResult(bool IsValid, IReadOnlyList<VerificationIssue> Issues);
}
