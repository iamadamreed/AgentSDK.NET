using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentSdk.StageGates;

/// <summary>
/// Deterministic supply-chain admission stage gate that classifies lockfile package entries
/// as <see cref="LockfileAdmissionVerdict.Allow"/>, <see cref="LockfileAdmissionVerdict.Review"/>,
/// <see cref="LockfileAdmissionVerdict.Hold"/>, or <see cref="LockfileAdmissionVerdict.Deny"/>,
/// routes private-scope packages to configured mirror registries, and scans unified diffs across
/// NuGet, npm, pnpm, Cargo, Go, Poetry, and uv lockfiles.
/// </summary>
public sealed partial class LockfileAdmissionStageGate : IStageGate
{
    private const string DirectoryPackagesPropsName = "Directory.Packages.props";

    private static readonly TimeSpan DefaultHoldAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan DefaultReviewAge = TimeSpan.FromDays(90);

    private static readonly HashSet<string> DefaultPopularPackages = new(StringComparer.OrdinalIgnoreCase)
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
    };

    private static readonly HashSet<string> IgnoredJsonContainerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "packages",
        "dependencies",
        "devDependencies",
        "peerDependencies",
        "optionalDependencies",
        "engines",
        "bin",
        "funding",
        "overrides",
        "scripts",
    };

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
    private readonly HashSet<string> _knownPopularPackages;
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
            ? new HashSet<string>(DefaultPopularPackages, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(knownPopularPackages, StringComparer.OrdinalIgnoreCase);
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

        int[] previous = new int[target.Length + 1];
        int[] current = new int[target.Length + 1];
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

            (previous, current) = (current, previous);
        }

        return previous[target.Length];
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
    public static IReadOnlyList<LockfilePackageEntry> ScanDiff(string diffText)
    {
        ArgumentNullException.ThrowIfNull(diffText);

        List<LockfilePackageEntry> results = [];
        DiffScanState? state = null;

        foreach (ReadOnlySpan<char> line in diffText.AsSpan().EnumerateLines())
        {
            if (UnifiedDiffScanner.TryParseGitHeader(line, out _, out string? gitNewPath))
            {
                FlushState(state, results);
                state = CreateStateIfLockfile(gitNewPath);
                continue;
            }

            if (UnifiedDiffScanner.TryParseNewFileHeader(line, out string? newPath, out bool isDeleted))
            {
                if (isDeleted)
                {
                    FlushState(state, results);
                    state = null;
                }
                else if (newPath is not null && (state is null || !string.Equals(state.Path, newPath, StringComparison.OrdinalIgnoreCase)))
                {
                    FlushState(state, results);
                    state = CreateStateIfLockfile(newPath);
                }

                continue;
            }

            if (state is null || UnifiedDiffScanner.TryParseOldFileHeader(line, out _) || UnifiedDiffScanner.IsHunkHeader(line))
            {
                continue;
            }

            ProcessDiffLine(state, line, results);
        }

        FlushState(state, results);
        return results;
    }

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

        return Task.FromResult(new GateVerdict(Name, status, findings, GetElapsedMs(startTimestamp), summary));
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

        foreach (string popular in _knownPopularPackages)
        {
            if (popular.Length < 4)
            {
                continue;
            }

            string popularUnscoped = StripScope(popular);
            int distance = ComputeLevenshteinDistance(unscoped.AsSpan(), popularUnscoped.AsSpan());
            if (distance == 1 || IsSingleAdjacentTransposition(unscoped.AsSpan(), popularUnscoped.AsSpan()))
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
        string trimmed = version.Trim();
        return string.Equals(trimmed, "0.0.1-security", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "0.0.0-security", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFloatingWildcardVersion(string version)
    {
        string trimmed = version.Trim();
        if (trimmed.Contains('*', StringComparison.Ordinal)
            || string.Equals(trimmed, "latest", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "next", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "canary", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "x", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (string segment in trimmed.Split(['.', '-', '+'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(segment, "x", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string StripScope(string packageName)
    {
        if (packageName.StartsWith('@') && packageName.IndexOf('/', StringComparison.Ordinal) is int slash and > 1)
        {
            return packageName[(slash + 1)..];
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

    private static DiffScanState? CreateStateIfLockfile(string? path)
    {
        if (path is null)
        {
            return null;
        }

        string? ecosystem = DetectEcosystem(path);
        return ecosystem is null ? null : new DiffScanState(GlobMatcher.NormalizePath(path), ecosystem);
    }

    private static void ProcessDiffLine(DiffScanState state, ReadOnlySpan<char> line, List<LockfilePackageEntry> results)
    {
        if (line.IsEmpty)
        {
            return;
        }

        char prefix = line[0];
        if (prefix is not ('+' or '-' or ' '))
        {
            return;
        }

        string content = line[1..].ToString();
        string fileName = Path.GetFileName(state.Path).ToLowerInvariant();
        switch (fileName)
        {
            case "directory.packages.props":
                if (prefix == '+')
                {
                    ParseDirectoryPackagesPropsLine(state, content, results);
                }

                break;

            case "packages.lock.json":
            case "package-lock.json":
                ParseJsonLockfileLine(state, fileName, prefix, content, results);
                break;

            case "pnpm-lock.yaml":
                ParsePnpmLockLine(state, prefix, content, results);
                break;

            case "cargo.lock":
            case "poetry.lock":
            case "uv.lock":
                ParseTomlLockLine(state, prefix, content, results);
                break;

            case "go.sum":
                ParseGoSumLine(state, prefix, content, results);
                break;
        }
    }

    private static void ParseDirectoryPackagesPropsLine(
        DiffScanState state,
        string content,
        List<LockfilePackageEntry> results)
    {
        Match match = PackageVersionXmlRegex().Match(content);
        if (!match.Success)
        {
            return;
        }

        string name = match.Groups["name"].Value.Trim();
        string version = match.Groups["version"].Value.Trim();
        results.Add(new LockfilePackageEntry
        {
            Name = name,
            Version = version,
            Ecosystem = state.Ecosystem,
            LockfilePath = state.Path,
        });
    }

    private static void ParseJsonLockfileLine(
        DiffScanState state,
        string fileName,
        char prefix,
        string content,
        List<LockfilePackageEntry> results)
    {
        Match keyMatch = JsonObjectKeyRegex().Match(content);
        if (keyMatch.Success)
        {
            string rawKey = keyMatch.Groups["key"].Value;
            if (!IgnoredJsonContainerKeys.Contains(rawKey))
            {
                FlushState(state, results);
                state.Name = StripNodeModulesPrefix(rawKey);
                state.Dirty = prefix == '+';
            }

            return;
        }

        Match propMatch = JsonStringPropRegex().Match(content);
        if (propMatch.Success)
        {
            ApplyJsonProp(state, fileName, prefix, propMatch.Groups["key"].Value, propMatch.Groups["val"].Value);
            return;
        }

        if (prefix == '+' && content.Contains("\"hasInstallScript\": true", StringComparison.OrdinalIgnoreCase))
        {
            state.HasInstallScripts = true;
            state.Dirty = true;
        }
    }

    private static void ApplyJsonProp(
        DiffScanState state,
        string fileName,
        char prefix,
        string key,
        string value)
    {
        bool isNugetLock = string.Equals(fileName, "packages.lock.json", StringComparison.Ordinal);
        if (prefix == '-')
        {
            if (string.Equals(key, "integrity", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "contentHash", StringComparison.OrdinalIgnoreCase))
            {
                state.SawRemovedIntegrity = true;
                state.Dirty = true;
            }

            return;
        }

        if (prefix != '+')
        {
            return;
        }

        state.Dirty = true;
        if (string.Equals(key, "version", StringComparison.OrdinalIgnoreCase)
            || (isNugetLock && string.Equals(key, "resolved", StringComparison.OrdinalIgnoreCase)))
        {
            state.Version = value;
        }
        else if (!isNugetLock && string.Equals(key, "resolved", StringComparison.OrdinalIgnoreCase))
        {
            state.ResolvedUrl = value;
        }
        else if (string.Equals(key, "integrity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "contentHash", StringComparison.OrdinalIgnoreCase))
        {
            state.Integrity = value;
            state.SawAddedIntegrity = true;
        }
    }

    private static void ParsePnpmLockLine(
        DiffScanState state,
        char prefix,
        string content,
        List<LockfilePackageEntry> results)
    {
        string trimmed = content.Trim();
        Match pkgMatch = PnpmPackageHeaderRegex().Match(trimmed);
        if (pkgMatch.Success && !trimmed.StartsWith("resolution:", StringComparison.OrdinalIgnoreCase))
        {
            FlushState(state, results);
            state.Name = pkgMatch.Groups["name"].Value.Trim();
            state.Version = pkgMatch.Groups["version"].Value.Trim();
            state.Dirty = prefix == '+';
            return;
        }

        if (prefix == '-')
        {
            if (trimmed.Contains("integrity:", StringComparison.OrdinalIgnoreCase))
            {
                state.SawRemovedIntegrity = true;
                state.Dirty = true;
            }

            return;
        }

        if (prefix != '+')
        {
            return;
        }

        Match intMatch = PnpmIntegrityRegex().Match(trimmed);
        if (intMatch.Success)
        {
            state.Integrity = intMatch.Groups["val"].Value.Trim();
            state.SawAddedIntegrity = true;
            state.Dirty = true;
        }

        Match urlMatch = PnpmTarballRegex().Match(trimmed);
        if (urlMatch.Success)
        {
            state.ResolvedUrl = urlMatch.Groups["val"].Value.Trim().Trim('\'', '"');
            state.Dirty = true;
        }

        if (trimmed.Contains("requiresBuild: true", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("hasInstallScript: true", StringComparison.OrdinalIgnoreCase))
        {
            state.HasInstallScripts = true;
            state.Dirty = true;
        }
    }

    private static void ParseTomlLockLine(
        DiffScanState state,
        char prefix,
        string content,
        List<LockfilePackageEntry> results)
    {
        string trimmed = content.Trim();
        if (string.Equals(trimmed, "[[package]]", StringComparison.Ordinal))
        {
            FlushState(state, results);
            state.Dirty = prefix == '+';
            return;
        }

        if (prefix == '-')
        {
            if (trimmed.Contains("checksum =", StringComparison.Ordinal)
                || trimmed.Contains("hash =", StringComparison.Ordinal))
            {
                state.SawRemovedIntegrity = true;
                state.Dirty = true;
            }

            return;
        }

        if (prefix != '+')
        {
            return;
        }

        foreach (Match kvMatch in TomlQuotedPropRegex().Matches(trimmed))
        {
            string key = kvMatch.Groups["key"].Value;
            string val = kvMatch.Groups["val"].Value;
            state.Dirty = true;
            ApplyTomlField(state, key, val);
        }
    }

    private static void ApplyTomlField(DiffScanState state, string key, string val)
    {
        switch (key)
        {
            case "name":
                state.Name = val;
                break;
            case "version":
                state.Version = val;
                break;
            case "source":
            case "url":
            case "git":
                state.ResolvedUrl = val;
                break;
            case "checksum":
            case "hash":
                state.Integrity = val;
                state.SawAddedIntegrity = true;
                break;
        }
    }

    private static void ParseGoSumLine(
        DiffScanState state,
        char prefix,
        string content,
        List<LockfilePackageEntry> results)
    {
        string[] parts = content.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return;
        }

        string key = $"{parts[0]} {parts[1]}";
        if (prefix == '-')
        {
            state.GoRemovedKeys.Add(key);
            return;
        }

        if (prefix != '+')
        {
            return;
        }

        state.GoAddedKeys.Add(key);
        string? integrity = parts.Length >= 3 ? parts[2] : null;
        results.Add(new LockfilePackageEntry
        {
            Name = parts[0],
            Version = parts[1],
            Ecosystem = state.Ecosystem,
            LockfilePath = state.Path,
            Integrity = integrity,
        });
    }

    private static void FlushState(DiffScanState? state, List<LockfilePackageEntry> results)
    {
        if (state is null)
        {
            return;
        }

        foreach (string removedKey in state.GoRemovedKeys)
        {
            if (!state.GoAddedKeys.Contains(removedKey))
            {
                string[] parts = removedKey.Split(' ', 2);
                results.Add(new LockfilePackageEntry
                {
                    Name = parts[0],
                    Version = parts.Length > 1 ? parts[1] : null,
                    Ecosystem = state.Ecosystem,
                    LockfilePath = state.Path,
                    IntegrityRemoved = true,
                });
            }
        }

        state.GoRemovedKeys.Clear();
        state.GoAddedKeys.Clear();

        if (state.Dirty && !string.IsNullOrWhiteSpace(state.Name))
        {
            results.Add(new LockfilePackageEntry
            {
                Name = state.Name,
                Version = state.Version,
                Ecosystem = state.Ecosystem,
                LockfilePath = state.Path,
                Integrity = state.Integrity,
                IntegrityRemoved = state.SawRemovedIntegrity && !state.SawAddedIntegrity,
                ResolvedUrl = state.ResolvedUrl,
                HasInstallScripts = state.HasInstallScripts,
            });
        }

        state.ResetEntry();
    }

    private static string StripNodeModulesPrefix(string key)
    {
        const string marker = "node_modules/";
        int idx = key.LastIndexOf(marker, StringComparison.Ordinal);
        return idx >= 0 ? key[(idx + marker.Length)..] : key;
    }

    private long GetElapsedMs(long startTimestamp) =>
        (long)_timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds;

    private sealed class DiffScanState(string path, string ecosystem)
    {
        public string Path { get; } = path;
        public string Ecosystem { get; } = ecosystem;
        public string? Name { get; set; }
        public string? Version { get; set; }
        public string? Integrity { get; set; }
        public string? ResolvedUrl { get; set; }
        public bool HasInstallScripts { get; set; }
        public bool SawRemovedIntegrity { get; set; }
        public bool SawAddedIntegrity { get; set; }
        public bool Dirty { get; set; }
        public HashSet<string> GoRemovedKeys { get; } = new(StringComparer.Ordinal);
        public HashSet<string> GoAddedKeys { get; } = new(StringComparer.Ordinal);

        public void ResetEntry()
        {
            Name = null;
            Version = null;
            Integrity = null;
            ResolvedUrl = null;
            HasInstallScripts = false;
            SawRemovedIntegrity = false;
            SawAddedIntegrity = false;
            Dirty = false;
        }
    }

    [GeneratedRegex(
        @"<PackageVersion\s+[^>]*?(?:Include|Update)=""(?<name>[^""]+)""[^>]*?Version=""(?<version>[^""]*)""",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PackageVersionXmlRegex();

    [GeneratedRegex(
        @"^\s*""(?<key>[^""]+)""\s*:\s*\{\s*$",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsonObjectKeyRegex();

    [GeneratedRegex(
        @"^\s*""(?<key>[^""]+)""\s*:\s*""(?<val>[^""]*)""",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsonStringPropRegex();

    [GeneratedRegex(
        @"^'?/?(?<name>@?[^@\s'():]+)@(?<version>[^'\s():]+)(?:\([^)]*\))?'?:\s*$",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PnpmPackageHeaderRegex();

    [GeneratedRegex(
        @"integrity:\s*(?<val>[^\s,}]+)",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PnpmIntegrityRegex();

    [GeneratedRegex(
        @"tarball:\s*(?<val>[^\s,}]+)",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex PnpmTarballRegex();

    [GeneratedRegex(
        @"(?<key>name|version|source|url|git|checksum|hash)\s*=\s*""(?<val>[^""]*)""",
        RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex TomlQuotedPropRegex();
}
