using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// SHA-256-verified binary pin store for harness CLIs (<c>claude</c>, <c>grok</c>, and <c>agy</c>)
/// that resolves executables outside auto-updater directories and fails closed on digest,
/// path, or version mismatch when strict pinning is enabled.
/// </summary>
public sealed class Sha256CliPinStore
{
    private const int Sha256HexLength = 64;
    private const int FileStreamBufferSize = 81920;

    private static readonly string[] s_defaultAutoUpdaterFragments =
    [
        "/.local/share/claude",
        "/.local/state/claude",
        "/.claude/local",
        "/appdata/local/claude",
        "/appdata/roaming/claude",
        "/.grok/updates",
        "/.grok/auto-update",
        "/appdata/local/grok/updates",
        "/.agy/updates",
        "/.antigravity/updates",
        "/appdata/local/agy/updates",
        "/appdata/local/antigravity/updates",
        "/auto-update",
        "/updater",
    ];

    private readonly ReadOnlyCollection<CliPinEntry> _entries;
    private readonly Dictionary<AgentProviderId, CliPinEntry> _byProvider;
    private readonly string[] _autoUpdaterFragments;

    /// <summary>
    /// Gets the default canonical executable names managed by this pin store.
    /// </summary>
    public static IReadOnlyList<string> DefaultSupportedExecutableNames { get; } =
        Array.AsReadOnly(["claude", "grok", "agy"]);

    /// <summary>
    /// Initializes a new instance of the <see cref="Sha256CliPinStore"/> class.
    /// </summary>
    /// <param name="entries">Configured pin entries keyed uniquely by <see cref="CliPinEntry.Provider"/>.</param>
    /// <param name="strictPinning">When <see langword="true"/>, mismatches, missing pins, and auto-updater paths fail closed.</param>
    /// <param name="disallowedAutoUpdaterDirectories">Optional extra directory fragments rejected as auto-updater locations.</param>
    /// <exception cref="ArgumentException">Thrown when an entry has an invalid executable name, invalid SHA-256 digest, or duplicate provider.</exception>
    public Sha256CliPinStore(
        IReadOnlyList<CliPinEntry> entries,
        bool strictPinning = true,
        IReadOnlyList<string>? disallowedAutoUpdaterDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        StrictPinning = strictPinning;
        List<CliPinEntry> normalized = new(entries.Count);
        _byProvider = new Dictionary<AgentProviderId, CliPinEntry>(entries.Count);

        foreach (CliPinEntry entry in entries)
        {
            CliPinEntry sanitized = NormalizeEntry(entry, nameof(entries));
            if (!_byProvider.TryAdd(sanitized.Provider, sanitized))
            {
                throw new ArgumentException(
                    $"Duplicate CLI pin entry configured for provider '{sanitized.Provider}'.",
                    nameof(entries));
            }

            normalized.Add(sanitized);
        }

        _entries = normalized.AsReadOnly();
        _autoUpdaterFragments = BuildAutoUpdaterFragments(disallowedAutoUpdaterDirectories);
    }

    /// <summary>Gets the immutable list of normalized pin entries in this store.</summary>
    public IReadOnlyList<CliPinEntry> Entries => _entries;

    /// <summary>Gets a value indicating whether verification failures fail closed.</summary>
    public bool StrictPinning { get; }

    /// <summary>
    /// Attempts to retrieve the pin entry for <paramref name="provider"/>.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="entry">The matching pin entry, if present.</param>
    /// <returns><see langword="true"/> if a pin entry exists; otherwise <see langword="false"/>.</returns>
    public bool TryGetPin(AgentProviderId provider, [NotNullWhen(true)] out CliPinEntry? entry) =>
        _byProvider.TryGetValue(provider, out entry);

    /// <summary>
    /// Retrieves the pin entry for <paramref name="provider"/>, throwing if none is configured.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <returns>The configured pin entry.</returns>
    /// <exception cref="InvalidOperationException">Thrown when no pin entry exists for <paramref name="provider"/>.</exception>
    public CliPinEntry GetRequiredPin(AgentProviderId provider) =>
        _byProvider.TryGetValue(provider, out CliPinEntry? entry)
            ? entry
            : throw new InvalidOperationException($"No SHA-256 CLI pin entry is configured for provider '{provider}'.");

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="path"/> resides inside a disallowed auto-updater directory.
    /// </summary>
    /// <param name="path">The candidate executable path (POSIX or Windows format).</param>
    /// <returns><see langword="true"/> if <paramref name="path"/> matches a disallowed auto-updater directory fragment.</returns>
    public bool IsInAutoUpdaterDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string normalized = NormalizePathForComparison(path);
        foreach (string fragment in _autoUpdaterFragments)
        {
            if (MatchesDirectoryFragment(normalized, fragment))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Computes the lowercase hexadecimal SHA-256 digest of <paramref name="filePath"/> asynchronously.
    /// </summary>
    /// <param name="filePath">Path to the executable file to hash.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The 64-character lowercase hexadecimal SHA-256 digest.</returns>
    public static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        FileStream stream = new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: FileStreamBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            byte[] digest = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
            return Convert.ToHexStringLower(digest);
        }
    }

    /// <summary>
    /// Resolves the executable path for <paramref name="provider"/> and verifies it against the configured SHA-256
    /// digest, auto-updater directory policy, and optional version pin.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="candidatePath">Optional explicit executable path or name overriding <see cref="CliPinEntry.ResolvedPath"/>.</param>
    /// <param name="actualVersion">Optional version string probed from the candidate binary to verify against <see cref="CliPinEntry.ExpectedVersion"/>.</param>
    /// <param name="fallbackCandidatePaths">Optional ordered candidate paths passed to <see cref="ExecutableResolver"/>.</param>
    /// <param name="searchPath">Optional host <c>PATH</c> override passed to <see cref="ExecutableResolver"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The resolved and verified executable path.</returns>
    /// <exception cref="AgentStartupException">Thrown when strict pinning fails due to a missing pin, auto-updater path, missing file, SHA-256 mismatch, or version mismatch.</exception>
    public async Task<string> ResolveVerifiedBinaryAsync(
        AgentProviderId provider,
        string? candidatePath = null,
        string? actualVersion = null,
        IReadOnlyList<string>? fallbackCandidatePaths = null,
        string? searchPath = null,
        CancellationToken ct = default)
    {
        if (!_byProvider.TryGetValue(provider, out CliPinEntry? entry))
        {
            if (StrictPinning)
            {
                throw new AgentStartupException($"No SHA-256 CLI pin is configured for provider '{provider}'.");
            }

            string fallbackName = string.IsNullOrWhiteSpace(candidatePath) ? provider.Value : candidatePath;
            return ExecutableResolver.Resolve(provider, fallbackName, fallbackCandidatePaths, searchPath);
        }

        string lookupTarget = !string.IsNullOrWhiteSpace(candidatePath)
            ? candidatePath
            : !string.IsNullOrWhiteSpace(entry.ResolvedPath)
                ? entry.ResolvedPath
                : entry.ExecutableName;

        string resolvedPath = ExecutableResolver.Resolve(provider, lookupTarget, fallbackCandidatePaths, searchPath);
        await VerifyBinaryAsync(provider, resolvedPath, actualVersion, ct).ConfigureAwait(false);
        return resolvedPath;
    }

    /// <summary>
    /// Verifies an already-resolved executable path against the provider's auto-updater path policy,
    /// SHA-256 digest pin, and optional version pin.
    /// </summary>
    /// <param name="provider">The harness provider identifier.</param>
    /// <param name="binaryPath">The filesystem path of the candidate executable.</param>
    /// <param name="actualVersion">Optional version string probed from the executable.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when verification succeeds.</returns>
    /// <exception cref="AgentStartupException">Thrown when strict pinning fails due to a missing pin, auto-updater path, missing file, SHA-256 mismatch, or version mismatch.</exception>
    public async Task VerifyBinaryAsync(
        AgentProviderId provider,
        string binaryPath,
        string? actualVersion = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(binaryPath);

        if (!_byProvider.TryGetValue(provider, out CliPinEntry? entry))
        {
            if (StrictPinning)
            {
                throw new AgentStartupException($"No SHA-256 CLI pin is configured for provider '{provider}'.");
            }

            return;
        }

        if (IsInAutoUpdaterDirectory(binaryPath) && StrictPinning)
        {
            throw new AgentStartupException(
                $"Refusing to launch CLI binary '{binaryPath}' for provider '{provider}' because it resides inside a disallowed auto-updater directory.");
        }

        if (!File.Exists(binaryPath))
        {
            throw new AgentStartupException(
                $"Pinned CLI binary '{binaryPath}' for provider '{provider}' does not exist.");
        }

        string actualSha256 = await ComputeSha256HexAsync(binaryPath, ct).ConfigureAwait(false);
        if (!DigestMatches(entry.ExpectedSha256, actualSha256) && StrictPinning)
        {
            throw new AgentStartupException(
                $"SHA-256 pin mismatch for provider '{provider}' binary '{binaryPath}': expected '{entry.ExpectedSha256}', actual '{actualSha256}'.");
        }

        VerifyVersionPin(entry, actualVersion);
    }

    private void VerifyVersionPin(CliPinEntry entry, string? actualVersion)
    {
        if (string.IsNullOrWhiteSpace(entry.ExpectedVersion) || actualVersion is null)
        {
            return;
        }

        string trimmedExpected = entry.ExpectedVersion.Trim();
        string trimmedActual = actualVersion.Trim();
        if (!string.Equals(trimmedExpected, trimmedActual, StringComparison.Ordinal) && StrictPinning)
        {
            throw new AgentStartupException(
                $"CLI version pin mismatch for provider '{entry.Provider}': expected '{trimmedExpected}', actual '{trimmedActual}'.");
        }
    }

    private static bool DigestMatches(string expectedLowerHex, string actualLowerHex)
    {
        byte[] expectedBytes = Encoding.ASCII.GetBytes(expectedLowerHex);
        byte[] actualBytes = Encoding.ASCII.GetBytes(actualLowerHex);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static CliPinEntry NormalizeEntry(CliPinEntry entry, string paramName)
    {
        ArgumentNullException.ThrowIfNull(entry, paramName);

        if (string.IsNullOrWhiteSpace(entry.ExecutableName))
        {
            throw new ArgumentException($"CLI pin entry for provider '{entry.Provider}' must specify ExecutableName.", paramName);
        }

        string normalizedSha256 = ValidateAndNormalizeSha256(entry.ExpectedSha256, entry.Provider, paramName);
        return entry with
        {
            ExecutableName = entry.ExecutableName.Trim(),
            ExpectedSha256 = normalizedSha256,
            ExpectedVersion = string.IsNullOrWhiteSpace(entry.ExpectedVersion) ? null : entry.ExpectedVersion.Trim(),
            ResolvedPath = string.IsNullOrWhiteSpace(entry.ResolvedPath) ? null : entry.ResolvedPath.Trim(),
        };
    }

    private static string ValidateAndNormalizeSha256(string expectedSha256, AgentProviderId provider, string paramName)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            throw new ArgumentException($"CLI pin entry for provider '{provider}' must specify ExpectedSha256.", paramName);
        }

        string trimmed = expectedSha256.Trim();
        if (trimmed.Length != Sha256HexLength)
        {
            throw new ArgumentException(
                $"CLI pin entry for provider '{provider}' must specify a {Sha256HexLength}-character hexadecimal SHA-256 digest.",
                paramName);
        }

        foreach (char ch in trimmed)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                throw new ArgumentException(
                    $"CLI pin entry for provider '{provider}' contains non-hexadecimal character '{ch}' in ExpectedSha256.",
                    paramName);
            }
        }

        return trimmed.ToLowerInvariant();
    }

    private static string[] BuildAutoUpdaterFragments(IReadOnlyList<string>? extraDirectories)
    {
        if (extraDirectories is null || extraDirectories.Count == 0)
        {
            return s_defaultAutoUpdaterFragments;
        }

        List<string> fragments = new(s_defaultAutoUpdaterFragments.Length + extraDirectories.Count);
        fragments.AddRange(s_defaultAutoUpdaterFragments);

        foreach (string extra in extraDirectories)
        {
            if (string.IsNullOrWhiteSpace(extra))
            {
                continue;
            }

            string normalized = NormalizePathForComparison(extra).TrimEnd('/');
            if (normalized.Length > 0)
            {
                fragments.Add(normalized);
            }
        }

        return [.. fragments];
    }

    private static string NormalizePathForComparison(string path)
    {
        string normalized = path.Trim().Replace('\\', '/');
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        bool isWindowsDrivePath = normalized.Length >= 2
            && char.IsAsciiLetter(normalized[0])
            && normalized[1] == ':';

        return normalized[0] == '/' || isWindowsDrivePath
            ? normalized
            : string.Concat("/", normalized);
    }

    private static bool MatchesDirectoryFragment(string normalizedPath, string fragment)
    {
        int index = normalizedPath.IndexOf(fragment, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            int end = index + fragment.Length;
            if (end == normalizedPath.Length || normalizedPath[end] == '/')
            {
                return true;
            }

            index = normalizedPath.IndexOf(fragment, end, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
