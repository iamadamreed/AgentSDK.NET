using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;

namespace AgentSdk.StageGates;

/// <summary>
/// Deterministic supply-chain admission stage gate that classifies lockfile package entries
/// as <see cref="LockfileAdmissionVerdict.Allow"/>, <see cref="LockfileAdmissionVerdict.Review"/>,
/// <see cref="LockfileAdmissionVerdict.Hold"/>, or <see cref="LockfileAdmissionVerdict.Deny"/>,
/// routes private-scope packages to configured mirror registries, and scans unified diffs across
/// NuGet, npm, pnpm, Cargo, Go, Poetry, and uv lockfiles.
/// </summary>
public sealed class LockfileAdmissionStageGate : IStageGate
{
    private const string DirectoryPackagesPropsName = "Directory.Packages.props";

    private static readonly TimeSpan DefaultHoldAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan DefaultReviewAge = TimeSpan.FromDays(90);
    private static readonly SearchValues<char> VersionSeparators = SearchValues.Create(['.', '-', '+']);

    private static readonly FrozenSet<string> DefaultPopularPackages = new[]
    {
        "lodash",
        "express",
        "react",
        "react-dom",
        "axios",
        "chalk",
        "commander",
        "typescript",
        "webpack",
        "eslint",
        "prettier",
        "Newtonsoft.Json",
        "Serilog",
        "Polly",
        "Dapper",
        "MediatR",
        "FluentValidation",
        "NLog",
        "serde",
        "tokio",
        "clap",
        "reqwest",
        "requests",
        "numpy",
        "pandas",
        "fastapi",
        "pytest",
        "pydantic",
        "urllib3",
        "click",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] UnapprovedUrlSchemes =
    [
        "http://",
        "git://",
        "git+http://",
        "git+https://",
        "git+ssh://",
        "ssh://",
        "github:",
        "gitlab:",
        "bitbucket:",
    ];

    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, string> _privateScopeRegistries;
    private readonly FrozenSet<string> _knownPopularPackages;
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _knownPopularPackagesLookup;
    private readonly List<string> _allowedSourcePrefixes;
    private readonly bool _requireIntegrity;
    private readonly TimeSpan _holdAgeThreshold;
    private readonly TimeSpan _reviewAgeThreshold;

    /// <summary>
    /// Initializes a new instance of the <see cref="LockfileAdmissionStageGate"/> class.
    /// </summary>
    /// <param name="name">Logical name of this gate.</param>
    /// <param name="timeProvider">Optional clock abstraction used for package-age calculations.</param>
    /// <param name="privateScopeRegistries">Optional mapping of private scope prefixes (for example <c>"@internal/"</c> or <c>"@internal/*"</c>) to mirror registry URLs.</param>
    /// <param name="knownPopularPackages">Optional override set of popular package names used for Levenshtein typosquat checks.</param>
    /// <param name="allowedSourcePrefixes">Optional URL prefixes permitted even when using git or HTTP schemes.</param>
    /// <param name="requireIntegrity">When <see langword="true"/>, non-CPM lockfile entries missing an integrity hash are denied.</param>
    /// <param name="holdAgeThreshold">Optional minimum age threshold below which packages are classified as <see cref="LockfileAdmissionVerdict.Hold"/> (default 7 days).</param>
    /// <param name="reviewAgeThreshold">Optional minimum age threshold below which packages are classified as <see cref="LockfileAdmissionVerdict.Review"/> (default 90 days).</param>
    public LockfileAdmissionStageGate(
        string name,
        TimeProvider? timeProvider = null,
        IReadOnlyDictionary<string, string>? privateScopeRegistries = null,
        IReadOnlySet<string>? knownPopularPackages = null,
        IReadOnlyList<string>? allowedSourcePrefixes = null,
        bool requireIntegrity = true,
        TimeSpan? holdAgeThreshold = null,
        TimeSpan? reviewAgeThreshold = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        Name = name;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _privateScopeRegistries = NormalizeScopeMap(privateScopeRegistries);
        _knownPopularPackages = knownPopularPackages is null
            ? DefaultPopularPackages
            : knownPopularPackages.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        _knownPopularPackagesLookup = _knownPopularPackages.GetAlternateLookup<ReadOnlySpan<char>>();
        _allowedSourcePrefixes = allowedSourcePrefixes is null ? [] : [.. allowedSourcePrefixes];
        _requireIntegrity = requireIntegrity;
        _holdAgeThreshold = holdAgeThreshold ?? DefaultHoldAge;
        _reviewAgeThreshold = reviewAgeThreshold ?? DefaultReviewAge;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="path"/> identifies one of the supported
    /// dependency manifest or lockfile formats.
    /// </summary>
    /// <param name="path">Relative or absolute file path.</param>
    /// <returns><see langword="true"/> if recognized as a supported lockfile path.</returns>
    public static bool IsLockfilePath(string path) => DetectEcosystem(path) is not null;

    /// <summary>
    /// Maps a lockfile path to its ecosystem token, or returns <see langword="null"/> if unrecognized.
    /// </summary>
    /// <param name="path">Relative or absolute file path.</param>
    /// <returns>The ecosystem token, or <see langword="null"/>.</returns>
    public static string? DetectEcosystem(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        ReadOnlySpan<char> fileName = Path.GetFileName(path.AsSpan());
        return LockfileDiffScanner.DetectFormat(fileName).Ecosystem;
    }

    /// <summary>
    /// Computes the case-insensitive Levenshtein edit distance between <paramref name="source"/>
    /// and <paramref name="target"/>.
    /// </summary>
    /// <param name="source">The first character span.</param>
    /// <param name="target">The second character span.</param>
    /// <returns>The minimum single-character edit distance.</returns>
    public static int ComputeLevenshteinDistance(ReadOnlySpan<char> source, ReadOnlySpan<char> target)
    {
        if (source.IsEmpty)
        {
            return target.Length;
        }

        if (target.IsEmpty)
        {
            return source.Length;
        }

        int rowLength = target.Length + 1;
        int totalLength = rowLength * 2;
        int[]? rented = totalLength > 256 ? ArrayPool<int>.Shared.Rent(totalLength) : null;
        try
        {
            Span<int> buffer = rented is null ? stackalloc int[256] : rented.AsSpan(0, totalLength);
            Span<int> previous = buffer[..rowLength];
            Span<int> current = buffer.Slice(rowLength, rowLength);

            for (int j = 0; j <= target.Length; j++)
            {
                previous[j] = j;
            }

            for (int i = 1; i <= source.Length; i++)
            {
                current[0] = i;
                char sc = char.ToLowerInvariant(source[i - 1]);
                for (int j = 1; j <= target.Length; j++)
                {
                    int cost = sc == char.ToLowerInvariant(target[j - 1]) ? 0 : 1;
                    int deletion = previous[j] + 1;
                    int insertion = current[j - 1] + 1;
                    int substitution = previous[j - 1] + cost;
                    current[j] = Math.Min(Math.Min(deletion, insertion), substitution);
                }

                Span<int> temp = previous;
                previous = current;
                current = temp;
            }

            return previous[target.Length];
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<int>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// Classifies a single <see cref="LockfilePackageEntry"/> deterministically.
    /// </summary>
    /// <param name="entry">The package entry to classify.</param>
    /// <returns>The structured admission verdict.</returns>
    public LockfileAdmissionVerdict Classify(LockfilePackageEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        List<string>? reasons = null;
        bool hasDeny = EvaluateDenyRules(entry, ref reasons);
        bool hasHold = EvaluateAgeRules(entry, ref reasons, out bool hasAgeReview);
        bool hasReview = hasAgeReview | EvaluateReviewRules(entry, ref reasons);

        string? routedRegistry = ResolveMirrorRegistry(entry);
        string decision = hasDeny
            ? LockfileAdmissionVerdict.Deny
            : hasHold
                ? LockfileAdmissionVerdict.Hold
                : hasReview
                    ? LockfileAdmissionVerdict.Review
                    : LockfileAdmissionVerdict.Allow;

        return new LockfileAdmissionVerdict(entry, decision, reasons ?? [], routedRegistry);
    }

    /// <summary>
    /// Classifies every entry in <paramref name="entries"/> in order.
    /// </summary>
    /// <param name="entries">The package entries to evaluate.</param>
    /// <returns>The ordered list of admission verdicts.</returns>
    public IReadOnlyList<LockfileAdmissionVerdict> ClassifyAll(IEnumerable<LockfilePackageEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        List<LockfileAdmissionVerdict> verdicts = [];
        foreach (LockfilePackageEntry entry in entries)
        {
            verdicts.Add(Classify(entry));
        }

        return verdicts;
    }

    /// <summary>
    /// Scans a unified git diff across all supported lockfile formats and extracts package entries.
    /// </summary>
    /// <param name="diffText">Unified git diff text.</param>
    /// <returns>The extracted package entries.</returns>
    public static IReadOnlyList<LockfilePackageEntry> ScanDiff(string diffText) =>
        LockfileDiffScanner.ScanDiff(diffText);

    /// <inheritdoc />
    public Task<GateVerdict> EvaluateAsync(StageGateContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();

        long startTimestamp = _timeProvider.GetTimestamp();
        List<GateFinding> findings = [];
        List<LockfilePackageEntry> scanned = string.IsNullOrWhiteSpace(context.CandidateDiffText)
            ? []
            : [.. ScanDiff(context.CandidateDiffText)];

        bool hasUnscannedLockfile = CheckForUnscannedLockfiles(context, scanned, findings);
        IReadOnlyList<LockfileAdmissionVerdict> verdicts = ClassifyAll(scanned);

        bool hasDeny = false;
        bool hasHoldOrReview = hasUnscannedLockfile;

        foreach (LockfileAdmissionVerdict verdict in verdicts)
        {
            if (verdict.IsDenied)
            {
                hasDeny = true;
                findings.Add(ToFinding(verdict, "error"));
            }
            else if (string.Equals(verdict.Decision, LockfileAdmissionVerdict.Hold, StringComparison.Ordinal)
                || string.Equals(verdict.Decision, LockfileAdmissionVerdict.Review, StringComparison.Ordinal))
            {
                hasHoldOrReview = true;
                findings.Add(ToFinding(verdict, "warning"));
            }
        }

        GateStatus status = hasDeny
            ? GateStatus.FailedTerminal
            : hasHoldOrReview
                ? GateStatus.AwaitingHuman
                : GateStatus.Passed;

        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Lockfile admission evaluated {verdicts.Count} package(s): {findings.Count} finding(s).");

        return Task.FromResult(new GateVerdict(Name, status, findings, _timeProvider.GetElapsedMs(startTimestamp), summary));
    }

    private bool EvaluateDenyRules(LockfilePackageEntry entry, ref List<string>? reasons)
    {
        bool hasDeny = false;
        if (string.IsNullOrWhiteSpace(entry.Name))
        {
            (reasons ??= []).Add("missing_name");
            hasDeny = true;
        }

        if (string.IsNullOrWhiteSpace(entry.Version))
        {
            (reasons ??= []).Add("missing_version");
            hasDeny = true;
        }
        else if (IsSecurityHolderVersion(entry.Version))
        {
            (reasons ??= []).Add("security_holder");
            hasDeny = true;
        }
        else if (IsFloatingWildcardVersion(entry.Version))
        {
            (reasons ??= []).Add("floating_version");
            hasDeny = true;
        }

        if (entry.IsSecurityHolder && (reasons is null || !reasons.Contains("security_holder", StringComparer.Ordinal)))
        {
            (reasons ??= []).Add("security_holder");
            hasDeny = true;
        }

        if (entry.IntegrityRemoved)
        {
            (reasons ??= []).Add("integrity_removed");
            hasDeny = true;
        }
        else if (_requireIntegrity && RequiresIntegrityHash(entry) && string.IsNullOrWhiteSpace(entry.Integrity))
        {
            (reasons ??= []).Add("missing_integrity");
            hasDeny = true;
        }

        if (!string.IsNullOrWhiteSpace(entry.ResolvedUrl) && IsUnapprovedResolvedUrl(entry.ResolvedUrl))
        {
            (reasons ??= []).Add("unapproved_source_url");
            hasDeny = true;
        }

        return hasDeny;
    }

    private bool EvaluateAgeRules(
        LockfilePackageEntry entry,
        ref List<string>? reasons,
        out bool hasReview)
    {
        hasReview = false;
        if (entry.PublishedAtUtc is not { } publishedAt)
        {
            return false;
        }

        TimeSpan age = _timeProvider.GetUtcNow() - publishedAt;
        if (age < _holdAgeThreshold)
        {
            (reasons ??= []).Add("package_age_hold");
            return true;
        }

        if (age < _reviewAgeThreshold)
        {
            (reasons ??= []).Add("package_age_review");
            hasReview = true;
        }

        return false;
    }

    private bool EvaluateReviewRules(LockfilePackageEntry entry, ref List<string>? reasons)
    {
        bool hasReview = false;
        if (entry.HasInstallScripts)
        {
            (reasons ??= []).Add("has_install_scripts");
            hasReview = true;
        }

        if (!string.IsNullOrWhiteSpace(entry.Name) && IsPotentialTyposquat(entry.Name, out string? target))
        {
            (reasons ??= []).Add($"typosquat_near:{target}");
            hasReview = true;
        }

        return hasReview;
    }

    private bool IsPotentialTyposquat(string packageName, out string? matchedPopular)
    {
        ReadOnlySpan<char> normalized = packageName.AsSpan().Trim();
        ReadOnlySpan<char> unscopedSpan = StripScope(normalized);
        if (_knownPopularPackagesLookup.Contains(normalized) || _knownPopularPackagesLookup.Contains(unscopedSpan))
        {
            matchedPopular = null;
            return false;
        }

        foreach (string popular in _knownPopularPackages)
        {
            if (popular.Length < 4)
            {
                continue;
            }

            ReadOnlySpan<char> popularSpan = StripScope(popular.AsSpan());
            if (Math.Abs(unscopedSpan.Length - popularSpan.Length) > 1)
            {
                continue;
            }

            if (ComputeLevenshteinDistance(unscopedSpan, popularSpan) == 1
                || IsSingleAdjacentTransposition(unscopedSpan, popularSpan))
            {
                matchedPopular = popular;
                return true;
            }
        }

        matchedPopular = null;
        return false;
    }

    private static bool IsSingleAdjacentTransposition(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (a.Length != b.Length || a.Length < 2)
        {
            return false;
        }

        int firstDiff = -1;
        for (int i = 0; i < a.Length; i++)
        {
            if (char.ToLowerInvariant(a[i]) != char.ToLowerInvariant(b[i]))
            {
                firstDiff = i;
                break;
            }
        }

        if (firstDiff < 0 || firstDiff + 1 >= a.Length)
        {
            return false;
        }

        if (char.ToLowerInvariant(a[firstDiff]) != char.ToLowerInvariant(b[firstDiff + 1])
            || char.ToLowerInvariant(a[firstDiff + 1]) != char.ToLowerInvariant(b[firstDiff]))
        {
            return false;
        }

        for (int i = firstDiff + 2; i < a.Length; i++)
        {
            if (char.ToLowerInvariant(a[i]) != char.ToLowerInvariant(b[i]))
            {
                return false;
            }
        }

        return true;
    }

    private bool IsUnapprovedResolvedUrl(string url)
    {
        ReadOnlySpan<char> trimmed = url.AsSpan().Trim();
        foreach (string allowed in _allowedSourcePrefixes)
        {
            if (trimmed.StartsWith(allowed, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string scheme in UnapprovedUrlSchemes)
            {
                if (trimmed.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        int queryOrHash = trimmed.IndexOfAny('?', '#');
        ReadOnlySpan<char> urlPath = queryOrHash >= 0 ? trimmed[..queryOrHash] : trimmed;
        return urlPath.EndsWith(".git", StringComparison.OrdinalIgnoreCase);
    }

    private string? ResolveMirrorRegistry(LockfilePackageEntry entry)
    {
        if (_privateScopeRegistries.Count == 0 || string.IsNullOrWhiteSpace(entry.Name))
        {
            return null;
        }

        ReadOnlySpan<char> name = entry.Name.AsSpan().Trim();
        ReadOnlySpan<char> scopeTrimmed = string.IsNullOrWhiteSpace(entry.Scope)
            ? ReadOnlySpan<char>.Empty
            : entry.Scope.AsSpan().Trim().TrimEnd('/');

        foreach (KeyValuePair<string, string> pair in _privateScopeRegistries)
        {
            if (name.StartsWith(pair.Key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }

            if (!scopeTrimmed.IsEmpty)
            {
                ReadOnlySpan<char> keyWithoutSlash = pair.Key.AsSpan().TrimEnd('/');
                if (scopeTrimmed.Equals(keyWithoutSlash, StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Value;
                }
            }
        }

        return null;
    }

    private static bool RequiresIntegrityHash(LockfilePackageEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.LockfilePath))
        {
            return true;
        }

        ReadOnlySpan<char> fileName = Path.GetFileName(entry.LockfilePath.AsSpan());
        return !fileName.Equals(DirectoryPackagesPropsName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSecurityHolderVersion(string version)
    {
        ReadOnlySpan<char> trimmed = version.AsSpan().Trim();
        return trimmed.Equals("0.0.1-security", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("0.0.0-security", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFloatingWildcardVersion(string version)
    {
        ReadOnlySpan<char> trimmed = version.AsSpan().Trim();
        if (trimmed.Contains('*')
            || trimmed.Equals("latest", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("next", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("canary", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("x", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (Range segment in trimmed.SplitAny(VersionSeparators))
        {
            if (trimmed[segment].Equals("x", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> StripScope(ReadOnlySpan<char> packageName)
    {
        if (packageName.StartsWith('@'))
        {
            int slash = packageName.IndexOf('/');
            if (slash > 1)
            {
                return packageName[(slash + 1)..];
            }
        }

        return packageName;
    }

    private static Dictionary<string, string> NormalizeScopeMap(IReadOnlyDictionary<string, string>? input)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        if (input is null)
        {
            return result;
        }

        foreach (KeyValuePair<string, string> pair in input)
        {
            if (string.IsNullOrWhiteSpace(pair.Key) || string.IsNullOrWhiteSpace(pair.Value))
            {
                continue;
            }

            string normalized = pair.Key.Trim().TrimEnd('*').TrimEnd('/') + "/";
            result[normalized] = pair.Value.Trim();
        }

        return result;
    }

    private static bool CheckForUnscannedLockfiles(
        StageGateContext context,
        List<LockfilePackageEntry> scanned,
        List<GateFinding> findings)
    {
        bool anyUnscanned = false;
        HashSet<string> scannedPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (LockfilePackageEntry entry in scanned)
        {
            if (!string.IsNullOrWhiteSpace(entry.LockfilePath))
            {
                scannedPaths.Add(GlobMatcher.NormalizePath(entry.LockfilePath));
            }
        }

        foreach (string changedPath in context.ChangedPaths)
        {
            string normalized = GlobMatcher.NormalizePath(changedPath);
            if (IsLockfilePath(normalized)
                && string.IsNullOrWhiteSpace(context.CandidateDiffText)
                && !scannedPaths.Contains(normalized))
            {
                anyUnscanned = true;
                findings.Add(new GateFinding(
                    "lockfile.unscanned_diff",
                    "warning",
                    normalized,
                    null,
                    $"Lockfile '{normalized}' changed without candidate diff text; cannot verify supply-chain admission."));
            }
        }

        return anyUnscanned;
    }

    private static GateFinding ToFinding(LockfileAdmissionVerdict verdict, string severity)
    {
        string reasonsText = string.Join(", ", verdict.Reasons);
        string registrySuffix = verdict.RoutedRegistry is null ? string.Empty : $" (registry: {verdict.RoutedRegistry})";
        return new GateFinding(
            $"lockfile.{verdict.Decision.ToLowerInvariant()}",
            severity,
            verdict.Entry.LockfilePath,
            null,
            $"[{verdict.Decision}] {verdict.Entry.Name}@{verdict.Entry.Version ?? "<missing>"}: {reasonsText}{registrySuffix}");
    }
}
