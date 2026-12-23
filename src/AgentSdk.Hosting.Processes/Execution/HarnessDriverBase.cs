using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Shared base class for <see cref="IHarnessDriver"/> implementations that enforces path validation
/// and constructs a zero-inherited, isolated process environment.
/// </summary>
public abstract class HarnessDriverBase : IHarnessDriver
{
    private static readonly string[] s_unixSystemBinDirectories =
    [
        "/usr/local/bin",
        "/usr/bin",
        "/bin",
        "/usr/sbin",
        "/sbin",
    ];

    /// <inheritdoc />
    public abstract AgentProviderId ProviderId { get; }

    /// <inheritdoc />
    public abstract AgentCapabilities StaticCapabilities { get; }

    /// <inheritdoc />
    public AgentLaunchPlan PlanLaunch(HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ValidateSpec(spec);

        string? executableDirectory = GetExecutableDirectory(spec);
        IReadOnlyDictionary<string, string> environment = BuildCleanEnvironment(spec, executableDirectory);
        return PlanProviderLaunch(spec, environment);
    }

    /// <inheritdoc />
    public abstract Task<IHarnessConnection> OpenConnectionAsync(
        HarnessStartSpec spec,
        ILineWriter stdin,
        IRuntimePermissionCallback permissionCallback,
        CancellationToken ct = default);

    /// <summary>
    /// Validates required directory paths and start-mode invariants on <paramref name="spec"/>.
    /// </summary>
    /// <param name="spec">The session start specification to validate.</param>
    protected virtual void ValidateSpec(HarnessStartSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(spec.VendorSessionId))
        {
            throw new ArgumentException("VendorSessionId must not be empty or whitespace.", nameof(spec));
        }
        ValidateRootedDirectory(spec.WorkingDirectory, nameof(spec.WorkingDirectory));
        ValidateRootedDirectory(spec.ConfigDirectory, nameof(spec.ConfigDirectory));
        ValidateRootedDirectory(spec.TempDirectory, nameof(spec.TempDirectory));

        if (spec.Mode == StartMode.Fork && string.IsNullOrWhiteSpace(spec.SourceVendorSessionId))
        {
            throw new ArgumentException(
                "SourceVendorSessionId is required when Mode is StartMode.Fork.",
                nameof(spec));
        }
    }

    /// <summary>
    /// Builds a clean environment dictionary from scratch with zero inherited host variables.
    /// </summary>
    /// <param name="spec">The validated session start specification.</param>
    /// <param name="executableDirectory">Optional directory containing the resolved CLI executable.</param>
    /// <returns>An immutable-view dictionary containing the isolated environment variables.</returns>
    protected virtual IReadOnlyDictionary<string, string> BuildCleanEnvironment(
        HarnessStartSpec spec,
        string? executableDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(spec);

        Dictionary<string, string> env = new(StringComparer.Ordinal)
        {
            ["HOME"] = Path.Combine(spec.ConfigDirectory, "home"),
            ["TMPDIR"] = spec.TempDirectory,
            ["XDG_CONFIG_HOME"] = Path.Combine(spec.ConfigDirectory, "xdg", "config"),
            ["XDG_DATA_HOME"] = Path.Combine(spec.ConfigDirectory, "xdg", "data"),
            ["XDG_STATE_HOME"] = Path.Combine(spec.ConfigDirectory, "xdg", "state"),
            ["XDG_CACHE_HOME"] = Path.Combine(spec.ConfigDirectory, "xdg", "cache"),
            ["PATH"] = BuildSafePath(spec.Bundle?.SkillBinDirectory, executableDirectory),
            ["LANG"] = "en_US.UTF-8",
        };

        if (spec.Bundle?.ExtraEnvironment is { Count: > 0 } extra)
        {
            foreach (KeyValuePair<string, string> kvp in extra)
            {
                env[kvp.Key] = kvp.Value;
            }
        }

        return env;
    }

    /// <summary>
    /// Optionally supplies the directory containing the provider CLI executable to prepend to <c>PATH</c>.
    /// </summary>
    /// <param name="spec">The validated session start specification.</param>
    /// <returns>The directory path, or <see langword="null"/> if not applicable.</returns>
    protected virtual string? GetExecutableDirectory(HarnessStartSpec spec) => null;

    /// <summary>
    /// Constructs the provider-specific <see cref="AgentLaunchPlan"/> using the validated spec and clean environment.
    /// </summary>
    /// <param name="spec">The validated session start specification.</param>
    /// <param name="cleanEnvironment">The zero-inherited base environment dictionary.</param>
    /// <returns>The completed launch plan.</returns>
    protected abstract AgentLaunchPlan PlanProviderLaunch(
        HarnessStartSpec spec,
        IReadOnlyDictionary<string, string> cleanEnvironment);

    private static void ValidateRootedDirectory(string path, string paramName)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException($"{paramName} must not be empty or whitespace.", paramName);
        }

        if (!Path.IsPathRooted(path))
        {
            throw new ArgumentException($"{paramName} must be an absolute rooted path: '{path}'.", paramName);
        }
    }

    private static string BuildSafePath(string? skillBinDirectory, string? executableDirectory)
    {
        List<string> entries = [];
        HashSet<string> seen = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        AddIfValid(skillBinDirectory, entries, seen);
        AddIfValid(executableDirectory, entries, seen);

        if (OperatingSystem.IsWindows())
        {
            AddIfValid(Environment.SystemDirectory, entries, seen);
            AddIfValid(Environment.GetFolderPath(Environment.SpecialFolder.Windows), entries, seen);
        }
        else
        {
            foreach (string systemDir in s_unixSystemBinDirectories)
            {
                AddIfValid(systemDir, entries, seen);
            }
        }

        return string.Join(Path.PathSeparator, entries);
    }

    private static void AddIfValid(string? directory, List<string> entries, HashSet<string> seen)
    {
        if (!string.IsNullOrWhiteSpace(directory) && seen.Add(directory))
        {
            entries.Add(directory);
        }
    }
}
