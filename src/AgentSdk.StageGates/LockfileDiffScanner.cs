using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace AgentSdk.StageGates;

/// <summary>
/// Unified diff scanner extracting <see cref="LockfilePackageEntry"/> records across
/// NuGet, npm, pnpm, Cargo, Go, Poetry, and uv lockfiles.
/// </summary>
internal static partial class LockfileDiffScanner
{
    private static readonly FrozenSet<string> IgnoredJsonContainerKeys = new[]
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
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> IgnoredJsonContainerKeysLookup =
        IgnoredJsonContainerKeys.GetAlternateLookup<ReadOnlySpan<char>>();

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

    private static DiffScanState? CreateStateIfLockfile(string? path)
    {
        if (path is null)
        {
            return null;
        }

        string normalized = GlobMatcher.NormalizePath(path);
        ReadOnlySpan<char> fileName = Path.GetFileName(normalized.AsSpan());
        (string? ecosystem, LockfileFormat format) = DetectFormat(fileName);
        return ecosystem is null ? null : new DiffScanState(normalized, ecosystem, format);
    }

    internal static (string? Ecosystem, LockfileFormat Format) DetectFormat(ReadOnlySpan<char> fileName)
    {
        if (fileName.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase))
        {
            return ("nuget", LockfileFormat.DirectoryPackagesProps);
        }

        if (fileName.Equals("packages.lock.json", StringComparison.OrdinalIgnoreCase))
        {
            return ("nuget", LockfileFormat.NugetPackagesLockJson);
        }

        if (fileName.Equals("package-lock.json", StringComparison.OrdinalIgnoreCase))
        {
            return ("npm", LockfileFormat.NpmPackageLockJson);
        }

        if (fileName.Equals("pnpm-lock.yaml", StringComparison.OrdinalIgnoreCase))
        {
            return ("pnpm", LockfileFormat.PnpmLockYaml);
        }

        if (fileName.Equals("Cargo.lock", StringComparison.OrdinalIgnoreCase))
        {
            return ("cargo", LockfileFormat.TomlLock);
        }

        if (fileName.Equals("go.sum", StringComparison.OrdinalIgnoreCase))
        {
            return ("go", LockfileFormat.GoSum);
        }

        if (fileName.Equals("poetry.lock", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("uv.lock", StringComparison.OrdinalIgnoreCase))
        {
            return ("python", LockfileFormat.TomlLock);
        }

        return (null, LockfileFormat.Unknown);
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

        ReadOnlySpan<char> content = line[1..];
        switch (state.Format)
        {
            case LockfileFormat.DirectoryPackagesProps:
                if (prefix == '+')
                {
                    ParseDirectoryPackagesPropsLine(state, content, results);
                }

                break;

            case LockfileFormat.NugetPackagesLockJson:
            case LockfileFormat.NpmPackageLockJson:
                ParseJsonLockfileLine(state, prefix, content, results);
                break;

            case LockfileFormat.PnpmLockYaml:
                ParsePnpmLockLine(state, prefix, content.Trim(), results);
                break;

            case LockfileFormat.TomlLock:
                ParseTomlLockLine(state, prefix, content.Trim(), results);
                break;

            case LockfileFormat.GoSum:
                ParseGoSumLine(state, prefix, content.Trim(), results);
                break;
        }
    }

    private static void ParseDirectoryPackagesPropsLine(
        DiffScanState state,
        ReadOnlySpan<char> content,
        List<LockfilePackageEntry> results)
    {
        if (!content.Contains("<PackageVersion", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string text = content.ToString();
        Match match = PackageVersionXmlRegex().Match(text);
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
        char prefix,
        ReadOnlySpan<char> content,
        List<LockfilePackageEntry> results)
    {
        if (TryParseJsonObjectKey(content, out ReadOnlySpan<char> rawKey))
        {
            if (!IgnoredJsonContainerKeysLookup.Contains(rawKey))
            {
                FlushState(state, results);
                state.Name = StripNodeModulesPrefix(rawKey).ToString();
                state.Dirty = prefix == '+';
            }

            return;
        }

        // Context lines only carry enclosing object keys; skip property matching on unchanged lines.
        if (prefix == ' ')
        {
            return;
        }

        if (TryParseJsonStringProp(content, out ReadOnlySpan<char> key, out ReadOnlySpan<char> val))
        {
            ApplyJsonProp(state, prefix, key, val);
            return;
        }

        if (prefix == '+' && content.Contains("\"hasInstallScript\": true", StringComparison.OrdinalIgnoreCase))
        {
            state.HasInstallScripts = true;
            state.Dirty = true;
        }
    }

    private static bool TryParseJsonObjectKey(ReadOnlySpan<char> content, out ReadOnlySpan<char> key)
    {
        key = default;
        ReadOnlySpan<char> trimmed = content.Trim();
        if (trimmed.Length < 4 || trimmed[0] != '"' || trimmed[^1] != '{')
        {
            return false;
        }

        int closingQuote = trimmed[1..].IndexOf('"');
        if (closingQuote <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> afterKey = trimmed[(closingQuote + 2)..^1].Trim();
        if (!afterKey.Equals(":", StringComparison.Ordinal))
        {
            return false;
        }

        key = trimmed.Slice(1, closingQuote);
        return true;
    }

    private static bool TryParseJsonStringProp(
        ReadOnlySpan<char> content,
        out ReadOnlySpan<char> key,
        out ReadOnlySpan<char> value)
    {
        key = default;
        value = default;
        ReadOnlySpan<char> trimmed = content.TrimStart();
        if (trimmed.Length < 6 || trimmed[0] != '"')
        {
            return false;
        }

        int keyClose = trimmed[1..].IndexOf('"');
        if (keyClose <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> afterKey = trimmed[(keyClose + 2)..].TrimStart();
        if (afterKey.Length < 3 || afterKey[0] != ':')
        {
            return false;
        }

        ReadOnlySpan<char> valPart = afterKey[1..].TrimStart();
        if (valPart.Length < 2 || valPart[0] != '"')
        {
            return false;
        }

        int valClose = valPart[1..].IndexOf('"');
        if (valClose < 0)
        {
            return false;
        }

        key = trimmed.Slice(1, keyClose);
        value = valPart.Slice(1, valClose);
        return true;
    }

    private static void ApplyJsonProp(
        DiffScanState state,
        char prefix,
        ReadOnlySpan<char> key,
        ReadOnlySpan<char> value)
    {
        bool isNugetLock = state.Format == LockfileFormat.NugetPackagesLockJson;
        if (prefix == '-')
        {
            if (key.Equals("integrity", StringComparison.OrdinalIgnoreCase)
                || key.Equals("contentHash", StringComparison.OrdinalIgnoreCase))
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
        if (key.Equals("version", StringComparison.OrdinalIgnoreCase)
            || (isNugetLock && key.Equals("resolved", StringComparison.OrdinalIgnoreCase)))
        {
            state.Version = value.ToString();
        }
        else if (!isNugetLock && key.Equals("resolved", StringComparison.OrdinalIgnoreCase))
        {
            state.ResolvedUrl = value.ToString();
        }
        else if (key.Equals("integrity", StringComparison.OrdinalIgnoreCase)
            || key.Equals("contentHash", StringComparison.OrdinalIgnoreCase))
        {
            state.Integrity = value.ToString();
            state.SawAddedIntegrity = true;
        }
    }

    private static void ParsePnpmLockLine(
        DiffScanState state,
        char prefix,
        ReadOnlySpan<char> trimmed,
        List<LockfilePackageEntry> results)
    {
        if (trimmed.Contains('@')
            && trimmed.EndsWith(':')
            && !trimmed.StartsWith("resolution:", StringComparison.OrdinalIgnoreCase))
        {
            string trimmedStr = trimmed.ToString();
            Match pkgMatch = PnpmPackageHeaderRegex().Match(trimmedStr);
            if (pkgMatch.Success)
            {
                FlushState(state, results);
                state.Name = pkgMatch.Groups["name"].Value.Trim();
                state.Version = pkgMatch.Groups["version"].Value.Trim();
                state.Dirty = prefix == '+';
                return;
            }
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

        bool hasIntegrity = trimmed.Contains("integrity:", StringComparison.OrdinalIgnoreCase);
        bool hasTarball = trimmed.Contains("tarball:", StringComparison.OrdinalIgnoreCase);
        if (hasIntegrity || hasTarball)
        {
            ApplyPnpmAddedMetadata(state, trimmed.ToString(), hasIntegrity, hasTarball);
        }

        if (trimmed.Contains("requiresBuild: true", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("hasInstallScript: true", StringComparison.OrdinalIgnoreCase))
        {
            state.HasInstallScripts = true;
            state.Dirty = true;
        }
    }

    private static void ApplyPnpmAddedMetadata(DiffScanState state, string trimmedStr, bool hasIntegrity, bool hasTarball)
    {
        if (hasIntegrity)
        {
            Match intMatch = PnpmIntegrityRegex().Match(trimmedStr);
            if (intMatch.Success)
            {
                state.Integrity = intMatch.Groups["val"].Value.Trim();
                state.SawAddedIntegrity = true;
                state.Dirty = true;
            }
        }

        if (hasTarball)
        {
            Match urlMatch = PnpmTarballRegex().Match(trimmedStr);
            if (urlMatch.Success)
            {
                state.ResolvedUrl = urlMatch.Groups["val"].Value.Trim().Trim('\'', '"');
                state.Dirty = true;
            }
        }
    }

    private static void ParseTomlLockLine(
        DiffScanState state,
        char prefix,
        ReadOnlySpan<char> trimmed,
        List<LockfilePackageEntry> results)
    {
        if (trimmed.Equals("[[package]]", StringComparison.Ordinal))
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

        if (prefix != '+' || !trimmed.Contains('=') || !trimmed.Contains('"'))
        {
            return;
        }

        string trimmedStr = trimmed.ToString();
        foreach (Match kvMatch in TomlQuotedPropRegex().Matches(trimmedStr))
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
        ReadOnlySpan<char> trimmed,
        List<LockfilePackageEntry> results)
    {
        Span<Range> ranges = stackalloc Range[3];
        int count = trimmed.Split(ranges, ' ', StringSplitOptions.RemoveEmptyEntries);
        if (count < 2)
        {
            return;
        }

        string name = trimmed[ranges[0]].ToString();
        string version = trimmed[ranges[1]].ToString();
        (string Name, string Version) key = (name, version);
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
        string? integrity = count >= 3 ? trimmed[ranges[2]].ToString() : null;
        results.Add(new LockfilePackageEntry
        {
            Name = name,
            Version = version,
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

        foreach ((string name, string version) in state.GoRemovedKeys)
        {
            if (!state.GoAddedKeys.Contains((name, version)))
            {
                results.Add(new LockfilePackageEntry
                {
                    Name = name,
                    Version = version,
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

    private static ReadOnlySpan<char> StripNodeModulesPrefix(ReadOnlySpan<char> key)
    {
        const string marker = "node_modules/";
        int idx = key.LastIndexOf(marker, StringComparison.Ordinal);
        return idx >= 0 ? key[(idx + marker.Length)..] : key;
    }

    internal enum LockfileFormat
    {
        Unknown = 0,
        DirectoryPackagesProps,
        NugetPackagesLockJson,
        NpmPackageLockJson,
        PnpmLockYaml,
        TomlLock,
        GoSum,
    }

    private sealed class DiffScanState(string path, string ecosystem, LockfileFormat format)
    {
        public string Path { get; } = path;
        public string Ecosystem { get; } = ecosystem;
        public LockfileFormat Format { get; } = format;
        public string? Name { get; set; }
        public string? Version { get; set; }
        public string? Integrity { get; set; }
        public string? ResolvedUrl { get; set; }
        public bool HasInstallScripts { get; set; }
        public bool SawRemovedIntegrity { get; set; }
        public bool SawAddedIntegrity { get; set; }
        public bool Dirty { get; set; }
        public HashSet<(string Name, string Version)> GoRemovedKeys { get; } = [];
        public HashSet<(string Name, string Version)> GoAddedKeys { get; } = [];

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
