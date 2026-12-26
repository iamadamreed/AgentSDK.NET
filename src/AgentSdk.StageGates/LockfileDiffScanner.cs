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
        string fileName = Path.GetFileName(normalized);
        (string? ecosystem, LockfileFormat format) = fileName.ToLowerInvariant() switch
        {
            "directory.packages.props" => ("nuget", LockfileFormat.DirectoryPackagesProps),
            "packages.lock.json" => ("nuget", LockfileFormat.NugetPackagesLockJson),
            "package-lock.json" => ("npm", LockfileFormat.NpmPackageLockJson),
            "pnpm-lock.yaml" => ("pnpm", LockfileFormat.PnpmLockYaml),
            "cargo.lock" => ("cargo", LockfileFormat.TomlLock),
            "go.sum" => ("go", LockfileFormat.GoSum),
            "poetry.lock" => ("python", LockfileFormat.TomlLock),
            "uv.lock" => ("python", LockfileFormat.TomlLock),
            _ => (null, LockfileFormat.Unknown),
        };

        return ecosystem is null ? null : new DiffScanState(normalized, ecosystem, format);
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
                    ParseDirectoryPackagesPropsLine(state, content.ToString(), results);
                }

                break;

            case LockfileFormat.NugetPackagesLockJson:
            case LockfileFormat.NpmPackageLockJson:
                ParseJsonLockfileLine(state, prefix, content.ToString(), results);
                break;

            case LockfileFormat.PnpmLockYaml:
                ParsePnpmLockLine(state, prefix, content.Trim().ToString(), results);
                break;

            case LockfileFormat.TomlLock:
                ParseTomlLockLine(state, prefix, content.Trim().ToString(), results);
                break;

            case LockfileFormat.GoSum:
                ParseGoSumLine(state, prefix, content.Trim(), results);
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
            ApplyJsonProp(state, prefix, propMatch.Groups["key"].Value, propMatch.Groups["val"].Value);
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
        char prefix,
        string key,
        string value)
    {
        bool isNugetLock = state.Format == LockfileFormat.NugetPackagesLockJson;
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
        string trimmed,
        List<LockfilePackageEntry> results)
    {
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
        string trimmed,
        List<LockfilePackageEntry> results)
    {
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
        ReadOnlySpan<char> trimmed,
        List<LockfilePackageEntry> results)
    {
        Span<Range> ranges = stackalloc Range[3];
        int count = trimmed.Split(ranges, ' ', StringSplitOptions.RemoveEmptyEntries);
        if (count < 2)
        {
            return;
        }

        ReadOnlySpan<char> nameSpan = trimmed[ranges[0]];
        ReadOnlySpan<char> versionSpan = trimmed[ranges[1]];
        string key = string.Concat(nameSpan, " ", versionSpan);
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
            Name = nameSpan.ToString(),
            Version = versionSpan.ToString(),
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
                int space = removedKey.IndexOf(' ', StringComparison.Ordinal);
                string name = space >= 0 ? removedKey[..space] : removedKey;
                string? version = space >= 0 ? removedKey[(space + 1)..] : null;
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

    private static string StripNodeModulesPrefix(string key)
    {
        const string marker = "node_modules/";
        int idx = key.LastIndexOf(marker, StringComparison.Ordinal);
        return idx >= 0 ? key[(idx + marker.Length)..] : key;
    }

    private enum LockfileFormat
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
