namespace AgentSdk.Capabilities.Tools;

/// <summary>
/// Probes host CLI toolchains via <see cref="ICommandProbeRunner"/> and validates required
/// <see cref="ToolchainSpec"/> constraints using <see cref="SemVerRangeMatcher"/>.
/// </summary>
public sealed class WorkerToolchainProbe
{
    private readonly ICommandProbeRunner _runner;
    private readonly Func<string, string?> _pathResolver;

    /// <summary>
    /// Initializes a new instance of <see cref="WorkerToolchainProbe"/>.
    /// </summary>
    /// <param name="runner">The command runner used to query tool versions.</param>
    /// <param name="pathResolver">Optional resolver mapping executable names to full paths.</param>
    public WorkerToolchainProbe(ICommandProbeRunner runner, Func<string, string?>? pathResolver = null)
    {
        ArgumentNullException.ThrowIfNull(runner);
        _runner = runner;
        _pathResolver = pathResolver ?? ResolveOnPath;
    }

    /// <summary>
    /// Probes each requested toolchain name and returns discovered toolchains sorted by name.
    /// </summary>
    /// <param name="toolchainNames">The executable names to probe.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The discovered toolchains sorted lexicographically by <see cref="InstalledToolchain.Name"/>.</returns>
    public async Task<IReadOnlyList<InstalledToolchain>> ProbeAsync(
        IReadOnlyList<string> toolchainNames,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(toolchainNames);

        SortedSet<string> uniqueNames = new(StringComparer.Ordinal);
        foreach (string name in toolchainNames)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                uniqueNames.Add(name.Trim());
            }
        }

        List<InstalledToolchain> discovered = [];
        foreach (string name in uniqueNames)
        {
            ct.ThrowIfCancellationRequested();

            string? resolvedPath = _pathResolver(name);
            if (string.IsNullOrWhiteSpace(resolvedPath))
            {
                continue;
            }

            (int exitCode, string stdout) = await _runner.RunAsync(resolvedPath, ["--version"], ct).ConfigureAwait(false);
            string? version = exitCode == 0 ? SemVerRangeMatcher.ExtractFirstVersion(stdout) : null;
            if (version is null)
            {
                (exitCode, stdout) = await _runner.RunAsync(resolvedPath, ["-V"], ct).ConfigureAwait(false);
                version = exitCode == 0 ? SemVerRangeMatcher.ExtractFirstVersion(stdout) : null;
            }

            if (version is not null)
            {
                discovered.Add(new InstalledToolchain(name, version, resolvedPath));
            }
        }

        return discovered;
    }

    /// <summary>
    /// Checks whether <paramref name="installed"/> satisfies every requirement in <paramref name="required"/>.
    /// </summary>
    /// <param name="installed">Toolchains discovered on a worker.</param>
    /// <param name="required">Toolchain constraints required by an agent or skill.</param>
    /// <returns><see langword="true"/> when all requirements are satisfied; otherwise <see langword="false"/>.</returns>
    public static bool SatisfiesAll(
        IReadOnlyList<InstalledToolchain> installed,
        IReadOnlyList<ToolchainSpec> required)
        => FindMissing(installed, required).Count == 0;

    /// <summary>
    /// Returns any required toolchain specs that are missing or whose installed version does not match.
    /// </summary>
    /// <param name="installed">Toolchains discovered on a worker.</param>
    /// <param name="required">Toolchain constraints required by an agent or skill.</param>
    /// <returns>The unsatisfied specs sorted lexicographically by name.</returns>
    public static IReadOnlyList<ToolchainSpec> FindMissing(
        IReadOnlyList<InstalledToolchain> installed,
        IReadOnlyList<ToolchainSpec> required)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(required);

        Dictionary<string, InstalledToolchain> map = new(StringComparer.Ordinal);
        foreach (InstalledToolchain tool in installed)
        {
            map[tool.Name] = tool;
        }

        List<ToolchainSpec> missing = [];
        foreach (ToolchainSpec spec in required)
        {
            if (!map.TryGetValue(spec.Name, out InstalledToolchain? found)
                || !SemVerRangeMatcher.IsMatch(found.Version, spec.VersionRange))
            {
                missing.Add(spec);
            }
        }

        missing.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return missing;
    }

    private static string? ResolveOnPath(string executable)
    {
        if (Path.IsPathRooted(executable) && File.Exists(executable))
        {
            return executable;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        string[] dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string dir in dirs)
        {
            string candidate = Path.Combine(dir, executable);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            if (OperatingSystem.IsWindows())
            {
                string exeCandidate = string.Concat(candidate, ".exe");
                if (File.Exists(exeCandidate))
                {
                    return exeCandidate;
                }
            }
        }

        return null;
    }
}
