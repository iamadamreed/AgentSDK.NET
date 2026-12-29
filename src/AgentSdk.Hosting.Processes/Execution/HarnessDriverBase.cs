using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;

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

    private static readonly HashSet<string> s_reservedIsolationEnvKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH",
        "HOME",
        "TMPDIR",
        "TEMP",
        "TMP",
        "XDG_CONFIG_HOME",
        "XDG_DATA_HOME",
        "XDG_STATE_HOME",
        "XDG_CACHE_HOME",
    };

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

        foreach (string dir in spec.AdditionalPathDirectories)
        {
            ValidateRootedDirectory(dir, nameof(spec.AdditionalPathDirectories));
        }

        StringComparer keyComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        Dictionary<string, string> env = new(keyComparer)
        {
            ["HOME"] = Path.Combine(spec.ConfigDirectory, "home"),
            ["TMPDIR"] = spec.TempDirectory,
            ["XDG_CONFIG_HOME"] = Path.Combine(spec.ConfigDirectory, "xdg", "config"),
            ["XDG_DATA_HOME"] = Path.Combine(spec.ConfigDirectory, "xdg", "data"),
            ["XDG_STATE_HOME"] = Path.Combine(spec.ConfigDirectory, "xdg", "state"),
            ["XDG_CACHE_HOME"] = Path.Combine(spec.ConfigDirectory, "xdg", "cache"),
            ["PATH"] = BuildSafePath(spec.Bundle?.SkillBinDirectory, executableDirectory, spec.AdditionalPathDirectories),
            ["LANG"] = "en_US.UTF-8",
        };

        if (OperatingSystem.IsWindows())
        {
            env["TEMP"] = spec.TempDirectory;
            env["TMP"] = spec.TempDirectory;
        }

        OverlayEnvironmentVariables(env, spec);
        return env;
    }

    private static void OverlayEnvironmentVariables(Dictionary<string, string> env, HarnessStartSpec spec)
    {
        if (spec.Bundle?.ExtraEnvironment is { Count: > 0 } bundleExtra)
        {
            foreach (KeyValuePair<string, string> kvp in bundleExtra)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key) || s_reservedIsolationEnvKeys.Contains(kvp.Key))
                {
                    continue;
                }

                env[kvp.Key] = kvp.Value;
            }
        }

        if (spec.ExtraEnvironment is { Count: > 0 } specExtra)
        {
            foreach (KeyValuePair<string, string> kvp in specExtra)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key))
                {
                    throw new ArgumentException("ExtraEnvironment cannot contain empty or whitespace variable names.", nameof(spec));
                }

                if (s_reservedIsolationEnvKeys.Contains(kvp.Key))
                {
                    throw new ArgumentException(
                        $"ExtraEnvironment cannot override reserved isolation variable '{kvp.Key}'. Use AdditionalPathDirectories for PATH additions.",
                        nameof(spec));
                }

                env[kvp.Key] = kvp.Value;
            }
        }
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

    /// <summary>
    /// Resolves the provider CLI executable using an explicit override when provided, or the default executable
    /// name against <paramref name="candidatePaths"/> and <paramref name="hostSearchPath"/>.
    /// </summary>
    /// <param name="executablePathOverride">Optional explicit path or command name overriding default lookup.</param>
    /// <param name="defaultExecutableName">The provider's default CLI command name.</param>
    /// <param name="candidatePaths">Ordered candidate paths probed before <paramref name="hostSearchPath"/> when no override is set.</param>
    /// <param name="hostSearchPath">Host <c>PATH</c> captured before isolating the child environment.</param>
    /// <returns>The resolved final executable path after following symlinks.</returns>
    protected string ResolveExecutablePath(
        string? executablePathOverride,
        string defaultExecutableName,
        IReadOnlyList<string>? candidatePaths,
        string? hostSearchPath)
    {
        if (executablePathOverride is not null)
        {
            bool isExplicitPath = Path.IsPathRooted(executablePathOverride)
                || executablePathOverride.Contains(Path.DirectorySeparatorChar)
                || executablePathOverride.Contains(Path.AltDirectorySeparatorChar);
            bool matchesDefault = !isExplicitPath
                && string.Equals(executablePathOverride, defaultExecutableName, StringComparison.OrdinalIgnoreCase);

            return ExecutableResolver.Resolve(
                ProviderId,
                executablePathOverride,
                candidatePaths: matchesDefault ? candidatePaths : null,
                searchPath: hostSearchPath);
        }

        return ExecutableResolver.Resolve(
            ProviderId,
            defaultExecutableName,
            candidatePaths: candidatePaths,
            searchPath: hostSearchPath);
    }

    /// <summary>
    /// Removes the specified environment variable keys from <paramref name="environment"/>.
    /// </summary>
    /// <param name="environment">The mutable environment dictionary to scrub.</param>
    /// <param name="keys">The environment variable names to remove.</param>
    protected static void ScrubEnvironmentVariables(
        IDictionary<string, string> environment,
        IReadOnlyList<string> keys)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(keys);

        for (int i = 0; i < keys.Count; i++)
        {
            environment.Remove(keys[i]);
        }
    }

    /// <summary>
    /// Copies any extra environment variables from <paramref name="auth"/> into <paramref name="environment"/>.
    /// </summary>
    /// <param name="auth">The account authentication material carrying optional extra environment entries.</param>
    /// <param name="environment">The mutable environment dictionary to update.</param>
    protected static void ApplyExtraAuthEnvironment(
        AccountAuthMaterial auth,
        IDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(environment);

        if (auth.ExtraEnvironment is { Count: > 0 } extraEnvironment)
        {
            foreach (KeyValuePair<string, string> kvp in extraEnvironment)
            {
                environment[kvp.Key] = kvp.Value;
            }
        }
    }

    /// <summary>
    /// Validates that <paramref name="profileDirectory"/> is non-empty and rooted, then returns its canonical
    /// absolute path without trailing directory separators.
    /// </summary>
    /// <param name="profileDirectory">The profile directory path to validate and canonicalize.</param>
    /// <returns>The canonical absolute profile directory path.</returns>
    protected static string ValidateAndCanonicalizeProfileDirectory(string? profileDirectory)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory))
        {
            throw new ArgumentException("ProfileDirectory must not be empty or whitespace.", nameof(profileDirectory));
        }

        if (!Path.IsPathRooted(profileDirectory))
        {
            throw new ArgumentException($"ProfileDirectory must be an absolute rooted path: '{profileDirectory}'.", nameof(profileDirectory));
        }

        return Path.GetFullPath(profileDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// Validates that <paramref name="vendorSessionId"/> is a safe single path segment without traversal characters.
    /// </summary>
    /// <param name="vendorSessionId">The vendor session identifier segment to validate.</param>
    protected static void ValidateSessionIdentifierSegment(string vendorSessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vendorSessionId);
        if (string.Equals(vendorSessionId, ".", StringComparison.Ordinal)
            || string.Equals(vendorSessionId, "..", StringComparison.Ordinal)
            || vendorSessionId.Contains('/', StringComparison.Ordinal)
            || vendorSessionId.Contains('\\', StringComparison.Ordinal)
            || vendorSessionId.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid vendor session identifier '{vendorSessionId}'.", nameof(vendorSessionId));
        }
    }

    /// <summary>
    /// Recursively copies files and subdirectories from <paramref name="sourceDir"/> to <paramref name="destinationDir"/>,
    /// optionally filtering files with <paramref name="shouldCopyFile"/>.
    /// </summary>
    /// <param name="sourceDir">The source directory path.</param>
    /// <param name="destinationDir">The destination directory path.</param>
    /// <param name="shouldCopyFile">Optional predicate evaluated for each source file path; return <see langword="false"/> to skip copying.</param>
    protected static void CopyDirectoryRecursive(
        string sourceDir,
        string destinationDir,
        Func<string, bool>? shouldCopyFile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDir);

        Directory.CreateDirectory(destinationDir);
        foreach (string filePath in Directory.EnumerateFiles(sourceDir))
        {
            if (shouldCopyFile is not null && !shouldCopyFile(filePath))
            {
                continue;
            }

            File.Copy(filePath, Path.Combine(destinationDir, Path.GetFileName(filePath)), overwrite: true);
        }

        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectoryRecursive(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)), shouldCopyFile);
        }
    }

    /// <summary>
    /// Formats a canonical <see cref="ReasoningEffort"/> level into its lowercase CLI wire value.
    /// </summary>
    /// <param name="effort">The reasoning effort level to format.</param>
    /// <returns>The wire value (<c>low</c>, <c>medium</c>, <c>high</c>, or <c>xhigh</c>).</returns>
    protected static string FormatReasoningEffort(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.ExtraHigh => "xhigh",
        _ => throw new ArgumentOutOfRangeException(nameof(effort), effort, "Unsupported reasoning effort level."),
    };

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

    private static string BuildSafePath(
        string? skillBinDirectory,
        string? executableDirectory,
        IReadOnlyList<string>? additionalPathDirectories)
    {
        List<string> entries = [];
        HashSet<string> seen = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        AddIfValid(skillBinDirectory, entries, seen);
        AddIfValid(executableDirectory, entries, seen);

        if (additionalPathDirectories is { Count: > 0 })
        {
            foreach (string dir in additionalPathDirectories)
            {
                AddIfValid(dir, entries, seen);
            }
        }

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
