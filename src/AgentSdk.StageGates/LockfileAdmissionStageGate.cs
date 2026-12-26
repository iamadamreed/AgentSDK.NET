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

        string fileName = Path.GetFileName(GlobMatcher.NormalizePath(path));
        return fileName.ToLowerInvariant() switch
        {
            "directory.packages.props" => "nuget",
            "packages.lock.json" => "nuget",
            "package-lock.json" => "npm",
            "pnpm-lock.yaml" => "pnpm",
            "cargo.lock" => "cargo",
            "go.sum" => "go",
            "poetry.lock" => "python",
            "uv.lock" => "python",
            _ => null,
        };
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

        List<string> denyReasons = [];
        List<string> holdReasons = [];
        List<string> reviewReasons = [];

        EvaluateDenyRules(entry, denyReasons);
        EvaluateAgeRules(entry, holdReasons, reviewReasons);
        EvaluateReviewRules(entry, reviewReasons);

        string? routedRegistry = ResolveMirrorRegistry(entry);
        List<string> allReasons = [.. denyReasons, .. holdReasons, .. reviewReasons];

        string decision = denyReasons.Count > 0
            ? LockfileAdmissionVerdict.Deny
            : holdReasons.Count > 0
                ? LockfileAdmissionVerdict.Hold
                : reviewReasons.Count > 0
                    ? LockfileAdmissionVerdict.Review
                    : LockfileAdmissionVerdict.Allow;

        return new LockfileAdmissionVerdict(entry, decision, allReasons, routedRegistry);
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

    private void EvaluateDenyRules(LockfilePackageEntry entry, List<string> denyReasons)
    {
        if (string.IsNullOrWhiteSpace(entry.Name))
        {
            denyReasons.Add("missing_name");
        }

        if (string.IsNullOrWhiteSpace(entry.Version))
        {
            denyReasons.Add("missing_version");
        }
        else if (IsSecurityHolderVersion(entry.Version))
        {
            denyReasons.Add("security_holder");
        }
        else if (IsFloatingWildcardVersion(entry.Version))
        {
            denyReasons.Add("floating_version");
        }

        if (entry.IsSecurityHolder && !denyReasons.Contains("security_holder", StringComparer.Ordinal))
        {
            denyReasons.Add("security_holder");
        }

        if (entry.IntegrityRemoved)
        {
            denyReasons.Add("integrity_removed");
        }
        else if (_requireIntegrity && RequiresIntegrityHash(entry) && string.IsNullOrWhiteSpace(entry.Integrity))
        {
            denyReasons.Add("missing_integrity");
        }

        if (!string.IsNullOrWhiteSpace(entry.ResolvedUrl) && IsUnapprovedResolvedUrl(entry.ResolvedUrl))
        {
            denyReasons.Add("unapproved_source_url");
        }
    }

    private void EvaluateAgeRules(
        LockfilePackageEntry entry,
        List<string> holdReasons,
        List<string> reviewReasons)
    {
        if (entry.PublishedAtUtc is not { } publishedAt)
        {
            return;
        }

        TimeSpan age = _timeProvider.GetUtcNow() - publishedAt;
        if (age < _holdAgeThreshold)
        {
            holdReasons.Add("package_age_hold");
        }
        else if (age < _reviewAgeThreshold)
        {
            reviewReasons.Add("package_age_review");
        }
    }

    private void EvaluateReviewRules(LockfilePackageEntry entry, List<string> reviewReasons)
    {
        if (entry.HasInstallScripts)
        {
            reviewReasons.Add("has_install_scripts");
        }

        if (!string.IsNullOrWhiteSpace(entry.Name) && IsPotentialTyposquat(entry.Name, out string? target))
        {
            reviewReasons.Add($"typosquat_near:{target}");
        }
    }

    private bool IsPotentialTyposquat(string packageName, out string? matchedPopular)
    {
        string normalized = packageName.Trim();
        string unscoped = StripScope(normalized);
        if (_knownPopularPackages.Contains(normalized) || _knownPopularPackages.Contains(unscoped))
        {
            matchedPopular = null;
            return false;
        }

        ReadOnlySpan<char> unscopedSpan = unscoped.AsSpan();
        foreach (string popular in _knownPopularPackages)
        {
            if (popular.Length < 4)
            {
                continue;
            }

            string popularUnscoped = StripScope(popular);
            if (Math.Abs(unscopedSpan.Length - popularUnscoped.Length) > 1)
            {
                continue;
            }

            ReadOnlySpan<char> popularSpan = popularUnscoped.AsSpan();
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
        string trimmed = url.Trim();
        foreach (string allowed in _allowedSourcePrefixes)
        {
            if (trimmed.StartsWith(allowed, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (string scheme in UnapprovedUrlSchemes)
        {
            if (trimmed.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        int queryOrHash = trimmed.IndexOfAny(['?', '#']);
        ReadOnlySpan<char> urlPath = queryOrHash >= 0 ? trimmed.AsSpan(0, queryOrHash) : trimmed.AsSpan();
        return urlPath.EndsWith(".git", StringComparison.OrdinalIgnoreCase);
    }

    private string? ResolveMirrorRegistry(LockfilePackageEntry entry)
    {
        if (_privateScopeRegistries.Count == 0 || string.IsNullOrWhiteSpace(entry.Name))
        {
            return null;
        }

        string name = entry.Name.Trim();
        foreach (KeyValuePair<string, string> pair in _privateScopeRegistries)
        {
            if (name.StartsWith(pair.Key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }

            if (!string.IsNullOrWhiteSpace(entry.Scope))
            {
                string normalizedScope = entry.Scope.Trim().TrimEnd('/') + "/";
                if (string.Equals(normalizedScope, pair.Key, StringComparison.OrdinalIgnoreCase))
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

        string fileName = Path.GetFileName(GlobMatcher.NormalizePath(entry.LockfilePath));
        return !string.Equals(fileName, DirectoryPackagesPropsName, StringComparison.OrdinalIgnoreCase);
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

    private static string StripScope(string packageName)
    {
        if (packageName.StartsWith('@'))
        {
            int slash = packageName.IndexOf('/', StringComparison.Ordinal);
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
