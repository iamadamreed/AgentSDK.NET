using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Probes Linux Bubblewrap (<c>bwrap</c>) availability and constructs deterministic argument lists
/// for isolated process execution.
/// </summary>
public static class LinuxBwrapSandboxBuilder
{
    private const string BackendName = "bubblewrap";
    private const string AppArmorUserNsPath = "/proc/sys/kernel/apparmor_restrict_unprivileged_userns";

    private static readonly string[] s_systemReadOnlyRoots =
    [
        "/usr",
        "/lib",
        "/lib64",
        "/bin",
        "/sbin",
        "/etc/resolv.conf",
        "/etc/ssl",
        "/etc/alternatives",
        "/opt",
    ];

    /// <summary>
    /// Checks whether Bubblewrap (and optionally <c>pasta</c>) can run unprivileged sandboxes on this host.
    /// </summary>
    /// <param name="findExecutable">Optional executable lookup delegate for deterministic testing.</param>
    /// <param name="isAppArmorUserNsRestricted">Optional AppArmor user namespace restriction probe.</param>
    /// <param name="requirePasta">When <see langword="true"/>, also verifies <c>pasta</c> is available on <c>PATH</c>.</param>
    /// <returns>The preflight availability report.</returns>
    public static SandboxPreflightResult CheckPreflight(
        Func<string, string?>? findExecutable = null,
        Func<bool>? isAppArmorUserNsRestricted = null,
        bool requirePasta = false)
    {
        Func<string, string?> lookup = findExecutable ?? DefaultFindExecutable;
        if (string.IsNullOrWhiteSpace(lookup("bwrap")))
        {
            return new SandboxPreflightResult(
                IsAvailable: false,
                Backend: BackendName,
                FailureReason: "Bubblewrap ('bwrap') executable was not found on PATH.");
        }

        Func<bool> appArmorProbe = isAppArmorUserNsRestricted ?? DefaultIsAppArmorUserNsRestricted;
        if (appArmorProbe())
        {
            return new SandboxPreflightResult(
                IsAvailable: false,
                Backend: BackendName,
                FailureReason: $"AppArmor restricts unprivileged user namespaces ({AppArmorUserNsPath} == 1).",
                AppArmorRestrictedUserNs: true);
        }

        if (requirePasta && string.IsNullOrWhiteSpace(lookup("pasta")))
        {
            return new SandboxPreflightResult(
                IsAvailable: false,
                Backend: BackendName,
                FailureReason: "Userspace NAT helper ('pasta') executable was not found on PATH.");
        }

        return new SandboxPreflightResult(IsAvailable: true, Backend: BackendName);
    }

    /// <summary>
    /// Builds the command-line argument vector passed to <c>bwrap</c>.
    /// </summary>
    /// <param name="plan">The child launch plan.</param>
    /// <param name="policy">The sandbox isolation policy.</param>
    /// <param name="seccompFdText">Optional inherited file descriptor text passed to <c>--seccomp</c>.</param>
    /// <param name="proxySocketPath">Optional host proxy Unix domain socket path bound read-only into the sandbox.</param>
    /// <param name="pathExists">Optional path existence predicate for deterministic cross-platform testing.</param>
    /// <returns>The discrete argument list for <c>bwrap</c>.</returns>
    public static IReadOnlyList<string> BuildArguments(
        AgentLaunchPlan plan,
        SandboxPolicy policy,
        string? seccompFdText = null,
        string? proxySocketPath = null,
        Func<string, bool>? pathExists = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(policy);

        Func<string, bool> exists = pathExists ?? Path.Exists;
        List<string> args =
        [
            "--die-with-parent",
            "--unshare-all",
            "--clearenv",
            "--new-session",
            "--proc", "/proc",
            "--dev", "/dev",
            "--tmpfs", "/tmp",
        ];

        AddNetworkFlags(args, policy, proxySocketPath);
        AddSystemRoots(args, exists);
        AddWorkspaceAndExtraMounts(args, plan, policy, exists);
        AddEnvironmentAndCommand(args, plan, seccompFdText);

        return args;
    }

    internal static string? DefaultFindExecutable(string name)
    {
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        if (pathEnv.Length == 0)
        {
            return null;
        }

        string[] directories = pathEnv.Split(
            Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (string directory in directories)
        {
            string candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool DefaultIsAppArmorUserNsRestricted()
    {
        try
        {
            if (!File.Exists(AppArmorUserNsPath))
            {
                return false;
            }

            string content = File.ReadAllText(AppArmorUserNsPath).Trim();
            return string.Equals(content, "1", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void AddNetworkFlags(List<string> args, SandboxPolicy policy, string? proxySocketPath)
    {
        if (policy.NetworkMode == SandboxNetworkMode.PastaUserspaceNat)
        {
            args.Add("--share-net");
            return;
        }

        // Explicitly unshare network namespace for None, ProxySocketAllowlist, and LoopbackOnly.
        args.Add("--unshare-net");

        if (policy.NetworkMode == SandboxNetworkMode.ProxySocketAllowlist)
        {
            string? effectiveSocket = string.IsNullOrWhiteSpace(proxySocketPath)
                ? policy.ProxySocketPath
                : proxySocketPath;
            if (!string.IsNullOrWhiteSpace(effectiveSocket))
            {
                args.Add("--ro-bind");
                args.Add(effectiveSocket);
                args.Add(effectiveSocket);
            }
        }
    }

    private static void AddSystemRoots(List<string> args, Func<string, bool> exists)
    {
        foreach (string root in s_systemReadOnlyRoots)
        {
            if (exists(root))
            {
                args.Add("--ro-bind");
                args.Add(root);
                args.Add(root);
            }
        }
    }

    private static void AddWorkspaceAndExtraMounts(
        List<string> args,
        AgentLaunchPlan plan,
        SandboxPolicy policy,
        Func<string, bool> exists)
    {
        string workdir = plan.WorkingDirectory;
        args.Add("--bind");
        args.Add(workdir);
        args.Add(workdir);

        if (plan.Environment.TryGetValue("TMPDIR", out string? tmpDir)
            && !string.IsNullOrWhiteSpace(tmpDir)
            && !string.Equals(tmpDir, "/tmp", StringComparison.Ordinal)
            && !string.Equals(tmpDir, workdir, StringComparison.Ordinal))
        {
            args.Add("--bind");
            args.Add(tmpDir);
            args.Add(tmpDir);
        }

        // Mount .git read-only AFTER the writable workspace bind so it shadows write access.
        if (policy.ReadOnlyGitMetadata)
        {
            string gitDir = Path.Combine(workdir, ".git");
            if (exists(gitDir))
            {
                args.Add("--ro-bind");
                args.Add(gitDir);
                args.Add(gitDir);
            }
        }

        foreach (string readOnlyPath in policy.ExtraReadOnlyPaths)
        {
            if (!string.IsNullOrWhiteSpace(readOnlyPath))
            {
                args.Add("--ro-bind");
                args.Add(readOnlyPath);
                args.Add(readOnlyPath);
            }
        }

        foreach (string writablePath in policy.ExtraWritablePaths)
        {
            if (!string.IsNullOrWhiteSpace(writablePath))
            {
                args.Add("--bind");
                args.Add(writablePath);
                args.Add(writablePath);
            }
        }
    }

    private static void AddEnvironmentAndCommand(List<string> args, AgentLaunchPlan plan, string? seccompFdText)
    {
        foreach (KeyValuePair<string, string> entry in plan.Environment.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            args.Add("--setenv");
            args.Add(entry.Key);
            args.Add(entry.Value);
        }

        args.Add("--chdir");
        args.Add(plan.WorkingDirectory);

        if (!string.IsNullOrWhiteSpace(seccompFdText))
        {
            args.Add("--seccomp");
            args.Add(seccompFdText);
        }

        args.Add("--");
        args.Add(plan.ExecutablePath);
        foreach (string arg in plan.Arguments)
        {
            args.Add(arg);
        }
    }
}
