using System.Globalization;
using System.Net;
using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Probes Linux Bubblewrap (<c>bwrap</c>) availability and constructs deterministic argument lists
/// for isolated process execution, including outermost-bwrap <c>pasta</c> wrapping, TCP-to-Unix proxy
/// bridging, container runtime socket guards, and FD-backed sensitive environment delivery.
/// </summary>
public static class LinuxBwrapSandboxBuilder
{
    /// <summary>Default in-sandbox loopback TCP port exposed by the TCP-to-Unix proxy bridge.</summary>
    public const int DefaultProxyBridgePort = 18080;

    private const string BackendName = "bubblewrap";
    private const string AppArmorUserNsPath = "/proc/sys/kernel/apparmor_restrict_unprivileged_userns";
    private const string ResolvConfPath = "/etc/resolv.conf";
    private const string ShSecretEnvLoader =
        "fd=\"$1\"; shift; eval \"$(cat <&\"$fd\")\"; eval \"exec ${fd}<&-\"; exec \"$@\"";
    private const string ShProxyBridgeWrapper =
        "socat=\"$1\"; host=\"$2\"; port=\"$3\"; sock=\"$4\"; shift 4; " +
        "\"$socat\" \"TCP-LISTEN:$port,bind=$host,fork,reuseaddr\" \"UNIX-CONNECT:$sock\" >/dev/null 2>&1 & " +
        "bridge_pid=$!; set +e; \"$@\"; rc=$?; " +
        "kill \"$bridge_pid\" 2>/dev/null || true; wait \"$bridge_pid\" 2>/dev/null || true; exit \"$rc\"";

    private static readonly string[] s_systemReadOnlyRoots =
    [
        "/usr",
        "/lib",
        "/lib64",
        "/bin",
        "/sbin",
        "/etc/ssl",
        "/etc/alternatives",
        "/opt",
    ];

    private static readonly string[] s_containerRuntimeSocketNames =
    [
        "docker.sock",
        "podman.sock",
        "containerd.sock",
    ];

    private static readonly string[] s_sensitiveEnvTokens =
    [
        "API_KEY",
        "ACCESS_KEY",
        "PRIVATE_KEY",
        "SECRET",
        "TOKEN",
        "PASSWORD",
        "PASSWD",
        "CREDENTIAL",
        "BEARER",
        "COOKIE",
        "SESSION_KEY",
    ];

    private static readonly string[] s_sensitiveEnvExactNames =
    [
        "AUTHORIZATION",
        "GOOGLE_APPLICATION_CREDENTIALS",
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
    /// Validates that no Docker, Podman, or containerd socket paths are mounted unless
    /// <see cref="SandboxPolicy.AllowContainerRuntimeSockets"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="policy">The sandbox policy to inspect.</param>
    /// <exception cref="AgentStartupException">Thrown when a forbidden container runtime socket path is configured.</exception>
    public static void ValidateContainerRuntimeSockets(SandboxPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.AllowContainerRuntimeSockets)
        {
            return;
        }

        ValidateSocketList(policy.ExtraReadOnlyPaths, nameof(policy.ExtraReadOnlyPaths));
        ValidateSocketList(policy.ExtraWritablePaths, nameof(policy.ExtraWritablePaths));
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="envVarName"/> carries a sensitive secret value
    /// that must never be passed via <c>bwrap --setenv</c> on <c>/proc/&lt;pid&gt;/cmdline</c>.
    /// </summary>
    /// <param name="envVarName">The environment variable name to inspect.</param>
    /// <returns><see langword="true"/> if the variable should be delivered via an inherited file descriptor.</returns>
    public static bool IsSensitiveEnvironmentVariable(string envVarName)
    {
        if (string.IsNullOrWhiteSpace(envVarName))
        {
            return false;
        }

        if (envVarName.EndsWith("_FILE", StringComparison.OrdinalIgnoreCase)
            || envVarName.EndsWith("_FILE_DESCRIPTOR", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (string exact in s_sensitiveEnvExactNames)
        {
            if (string.Equals(envVarName, exact, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (string token in s_sensitiveEnvTokens)
        {
            if (envVarName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Partitions <paramref name="environment"/> into non-sensitive entries safe for <c>--setenv</c>
    /// and sensitive entries that must be delivered via a scrubbed file descriptor.
    /// </summary>
    /// <param name="environment">The complete child environment dictionary.</param>
    /// <returns>The partitioned safe and sensitive environment dictionaries.</returns>
    public static (IReadOnlyDictionary<string, string> SafeEnvironment, IReadOnlyDictionary<string, string> SensitiveEnvironment)
        PartitionEnvironment(IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        Dictionary<string, string> safe = new(StringComparer.Ordinal);
        Dictionary<string, string> sensitive = new(StringComparer.Ordinal);

        foreach (KeyValuePair<string, string> entry in environment)
        {
            if (IsSensitiveEnvironmentVariable(entry.Key))
            {
                sensitive[entry.Key] = entry.Value;
            }
            else
            {
                safe[entry.Key] = entry.Value;
            }
        }

        return (safe, sensitive);
    }

    /// <summary>
    /// Formats sensitive environment variables as POSIX-safe single-quoted <c>export</c> statements
    /// suitable for delivery over an inherited file descriptor.
    /// </summary>
    /// <param name="sensitiveEnvironment">The sensitive key/value pairs to encode.</param>
    /// <returns>UTF-8 script text exporting the variables without exposing values on the command line.</returns>
    public static string FormatSecretEnvironmentScript(IReadOnlyDictionary<string, string> sensitiveEnvironment)
    {
        ArgumentNullException.ThrowIfNull(sensitiveEnvironment);
        StringBuilder sb = new(sensitiveEnvironment.Count * 64);

        foreach (KeyValuePair<string, string> entry in sensitiveEnvironment.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            ValidatePosixEnvName(entry.Key);
            if (entry.Value.Contains('\0', StringComparison.Ordinal))
            {
                throw new ArgumentException($"Environment variable '{entry.Key}' value must not contain NUL characters.", nameof(sensitiveEnvironment));
            }

            string escaped = entry.Value.Replace("'", "'\\''", StringComparison.Ordinal);
            sb.Append("export ").Append(entry.Key).Append("='").Append(escaped).Append("'\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Builds the argument vector for <c>pasta</c> run inside Bubblewrap with port forwarding disabled,
    /// gateway mapping disabled, and IPv4-only mode enforced to prevent IPv6 link-local bypass.
    /// </summary>
    /// <param name="innerCommand">The target command and arguments executed under <c>pasta</c>.</param>
    /// <param name="userNamespacePath">Optional existing user namespace path passed to <c>--userns</c>.</param>
    /// <param name="netNamespacePath">Optional existing network namespace path passed to <c>--netns</c>.</param>
    /// <returns>The discrete argument list for <c>pasta</c>.</returns>
    public static IReadOnlyList<string> BuildPastaArguments(
        IReadOnlyList<string> innerCommand,
        string? userNamespacePath = null,
        string? netNamespacePath = null)
    {
        ArgumentNullException.ThrowIfNull(innerCommand);
        if (innerCommand.Count == 0)
        {
            throw new ArgumentException("Inner command must contain at least an executable path.", nameof(innerCommand));
        }

        List<string> args = ["--config-net"];
        if (!string.IsNullOrWhiteSpace(userNamespacePath))
        {
            args.Add("--userns");
            args.Add(userNamespacePath);
        }

        if (!string.IsNullOrWhiteSpace(netNamespacePath))
        {
            args.Add("--netns");
            args.Add(netNamespacePath);
        }

        args.Add("-t");
        args.Add("none");
        args.Add("-u");
        args.Add("none");
        args.Add("-T");
        args.Add("none");
        args.Add("-U");
        args.Add("none");
        args.Add("--no-map-gw");
        args.Add("-4");
        args.Add("--");

        foreach (string item in innerCommand)
        {
            args.Add(item);
        }

        return args;
    }

    /// <summary>
    /// Builds a positional-parameter shell command that launches a local <c>socat</c> TCP-to-Unix proxy bridge
    /// on loopback inside the isolated network namespace before running <paramref name="innerCommand"/>.
    /// </summary>
    /// <param name="unixSocketPath">The bind-mounted host proxy Unix domain socket path.</param>
    /// <param name="innerCommand">The target command and arguments executed while the bridge runs.</param>
    /// <param name="loopbackPort">The in-sandbox loopback TCP port to listen on.</param>
    /// <param name="socatPath">Optional path to the <c>socat</c> executable.</param>
    /// <returns>The discrete command vector starting with <c>/bin/sh</c>.</returns>
    public static IReadOnlyList<string> BuildProxyBridgeCommand(
        string unixSocketPath,
        IReadOnlyList<string> innerCommand,
        int loopbackPort = DefaultProxyBridgePort,
        string? socatPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(unixSocketPath);
        ArgumentNullException.ThrowIfNull(innerCommand);
        if (innerCommand.Count == 0)
        {
            throw new ArgumentException("Inner command must contain at least an executable path.", nameof(innerCommand));
        }

        if (loopbackPort is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(loopbackPort), loopbackPort, "Loopback port must be between 1 and 65535.");
        }

        if (unixSocketPath.Contains('\0', StringComparison.Ordinal)
            || unixSocketPath.Contains('\r', StringComparison.Ordinal)
            || unixSocketPath.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException("Proxy Unix socket path must not contain NUL, CR, or LF characters.", nameof(unixSocketPath));
        }

        string resolvedSocat = string.IsNullOrWhiteSpace(socatPath) ? "socat" : socatPath;
        List<string> command =
        [
            "/bin/sh",
            "-c",
            ShProxyBridgeWrapper,
            "agentsdk-proxy-bridge",
            resolvedSocat,
            IPAddress.Loopback.ToString(),
            loopbackPort.ToString(CultureInfo.InvariantCulture),
            unixSocketPath,
        ];

        foreach (string item in innerCommand)
        {
            command.Add(item);
        }

        return command;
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
        string? seccompFdText,
        string? proxySocketPath,
        Func<string, bool>? pathExists)
    {
        return BuildArguments(plan, policy, seccompFdText, proxySocketPath, pathExists, secretEnvFdText: null, protectedPaths: null);
    }

    /// <summary>
    /// Builds the command-line argument vector passed to <c>bwrap</c> with optional FD-backed secret environment
    /// delivery and explicit protected paths.
    /// </summary>
    /// <param name="plan">The child launch plan.</param>
    /// <param name="policy">The sandbox isolation policy.</param>
    /// <param name="seccompFdText">Optional inherited file descriptor text passed to <c>--seccomp</c>.</param>
    /// <param name="proxySocketPath">Optional host proxy Unix domain socket path bound read-only into the sandbox.</param>
    /// <param name="pathExists">Optional path existence predicate for deterministic cross-platform testing.</param>
    /// <param name="secretEnvFdText">Optional inherited file descriptor number containing POSIX-quoted secret exports.</param>
    /// <param name="protectedPaths">Optional additional protected paths pinned read-only with ancestor self-binds.</param>
    /// <returns>The discrete argument list for <c>bwrap</c>.</returns>
    public static IReadOnlyList<string> BuildArguments(
        AgentLaunchPlan plan,
        SandboxPolicy policy,
        string? seccompFdText = null,
        string? proxySocketPath = null,
        Func<string, bool>? pathExists = null,
        string? secretEnvFdText = null,
        IReadOnlyList<string>? protectedPaths = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(policy);
        ValidateContainerRuntimeSockets(policy);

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
            "--tmpfs", "/run",
        ];

        AddNetworkFlags(args, policy, proxySocketPath);
        AddSystemRoots(args, policy, exists);
        AddWorkspaceAndExtraMounts(args, plan, policy, exists, protectedPaths);
        AddEnvironmentAndCommand(args, plan, seccompFdText, secretEnvFdText);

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

    private static void ValidateSocketList(IReadOnlyList<string> paths, string listName)
    {
        foreach (string rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            if (IsContainerRuntimeSocketPath(rawPath))
            {
                throw new AgentStartupException(
                    $"Refusing to mount container runtime socket '{rawPath}' from {listName} because AllowContainerRuntimeSockets is false.");
            }
        }
    }

    private static bool IsContainerRuntimeSocketPath(string rawPath)
    {
        if (MatchesContainerSocketName(rawPath))
        {
            return true;
        }

        try
        {
            FileSystemInfo? resolved = File.Exists(rawPath)
                ? File.ResolveLinkTarget(rawPath, returnFinalTarget: true)
                : null;
            if (resolved is not null && MatchesContainerSocketName(resolved.FullName))
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        return false;
    }

    private static bool MatchesContainerSocketName(string path)
    {
        string trimmed = path.TrimEnd('/', '\\');
        string fileName = Path.GetFileName(trimmed);
        foreach (string forbidden in s_containerRuntimeSocketNames)
        {
            if (string.Equals(fileName, forbidden, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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

    private static void AddSystemRoots(List<string> args, SandboxPolicy policy, Func<string, bool> exists)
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

        // Isolate /etc/resolv.conf unless pasta userspace NAT requires guest DNS resolution.
        if (exists(ResolvConfPath))
        {
            args.Add("--ro-bind");
            args.Add(policy.NetworkMode == SandboxNetworkMode.PastaUserspaceNat ? ResolvConfPath : "/dev/null");
            args.Add(ResolvConfPath);
        }
    }

    private static void AddWorkspaceAndExtraMounts(
        List<string> args,
        AgentLaunchPlan plan,
        SandboxPolicy policy,
        Func<string, bool> exists,
        IReadOnlyList<string>? protectedPaths)
    {
        string workdir = plan.WorkingDirectory;
        AddBindTriple(args, "--bind", workdir);

        if (plan.Environment.TryGetValue("TMPDIR", out string? tmpDir)
            && !string.IsNullOrWhiteSpace(tmpDir)
            && !string.Equals(tmpDir, "/tmp", StringComparison.Ordinal)
            && !string.Equals(tmpDir, workdir, StringComparison.Ordinal))
        {
            AddBindTriple(args, "--bind", tmpDir);
        }

        foreach (string readOnlyPath in policy.ExtraReadOnlyPaths)
        {
            if (!string.IsNullOrWhiteSpace(readOnlyPath))
            {
                AddProtectedReadOnlyBind(args, workdir, readOnlyPath);
            }
        }

        foreach (string writablePath in policy.ExtraWritablePaths)
        {
            if (!string.IsNullOrWhiteSpace(writablePath))
            {
                AddBindTriple(args, "--bind", writablePath);
            }
        }

        // Re-apply protected read-only binds and .git AFTER writable binds so nothing can shadow them writable.
        if (policy.ReadOnlyGitMetadata)
        {
            string gitDir = workdir.EndsWith('/') ? string.Concat(workdir, ".git") : string.Concat(workdir, "/.git");
            if (exists(gitDir))
            {
                AddProtectedReadOnlyBind(args, workdir, gitDir);
            }
        }

        if (protectedPaths is not null)
        {
            foreach (string protectedPath in protectedPaths)
            {
                if (!string.IsNullOrWhiteSpace(protectedPath) && exists(protectedPath))
                {
                    AddProtectedReadOnlyBind(args, workdir, protectedPath);
                }
            }
        }

        MaskDeniedReadPaths(args, workdir, policy.DeniedReadPaths, exists);
    }

    private static void AddProtectedReadOnlyBind(List<string> args, string workdir, string targetPath)
    {
        foreach (string ancestor in EnumerateAncestorsUnderRoot(workdir, targetPath))
        {
            // Self-bind parent directories as mount points so rename()/mv returns EBUSY.
            AddBindTriple(args, "--bind", ancestor);
        }

        AddBindTriple(args, "--ro-bind", targetPath);
    }

    private static void MaskDeniedReadPaths(
        List<string> args,
        string workdir,
        IReadOnlyList<string> deniedReadPaths,
        Func<string, bool> exists)
    {
        foreach (string deniedPath in deniedReadPaths)
        {
            if (string.IsNullOrWhiteSpace(deniedPath) || !IsPathUnder(deniedPath, workdir) || !exists(deniedPath))
            {
                continue;
            }

            if (Directory.Exists(deniedPath))
            {
                args.Add("--tmpfs");
                args.Add(deniedPath);
            }
            else
            {
                args.Add("--ro-bind");
                args.Add("/dev/null");
                args.Add(deniedPath);
            }
        }
    }

    private static List<string> EnumerateAncestorsUnderRoot(string rootPath, string targetPath)
    {
        List<string> ancestors = [];
        string normalizedRoot = rootPath.Replace('\\', '/').TrimEnd('/');
        string trimmedTarget = targetPath.Replace('\\', '/').TrimEnd('/');
        int lastSlash = trimmedTarget.LastIndexOf('/');
        string current = lastSlash > 0 ? trimmedTarget[..lastSlash] : string.Empty;

        while (current.Length > 0 && IsPathStrictlyUnder(current, normalizedRoot))
        {
            ancestors.Add(current);
            int slash = current.LastIndexOf('/');
            if (slash <= 0)
            {
                break;
            }

            current = current[..slash];
        }

        ancestors.Reverse();
        return ancestors;
    }

    private static bool IsPathUnder(string candidate, string root)
    {
        string normCandidate = candidate.Replace('\\', '/').TrimEnd('/');
        string normRoot = root.Replace('\\', '/').TrimEnd('/');
        return string.Equals(normCandidate, normRoot, StringComparison.Ordinal)
            || IsPathStrictlyUnder(normCandidate, normRoot);
    }

    private static bool IsPathStrictlyUnder(string candidate, string root)
    {
        string normCandidate = candidate.Replace('\\', '/').TrimEnd('/');
        string normRoot = root.Replace('\\', '/').TrimEnd('/');
        return normCandidate.Length > normRoot.Length
            && normCandidate.StartsWith(normRoot, StringComparison.Ordinal)
            && normCandidate[normRoot.Length] == '/';
    }

    private static void AddBindTriple(List<string> args, string flag, string path)
    {
        args.Add(flag);
        args.Add(path);
        args.Add(path);
    }

    private static void AddEnvironmentAndCommand(
        List<string> args,
        AgentLaunchPlan plan,
        string? seccompFdText,
        string? secretEnvFdText)
    {
        (IReadOnlyDictionary<string, string> safeEnv, _) = PartitionEnvironment(plan.Environment);
        foreach (KeyValuePair<string, string> entry in safeEnv.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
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
        if (!string.IsNullOrWhiteSpace(secretEnvFdText))
        {
            if (!int.TryParse(secretEnvFdText, NumberStyles.None, CultureInfo.InvariantCulture, out int fd) || fd < 3)
            {
                throw new ArgumentException($"Secret environment FD must be an integer >= 3, got '{secretEnvFdText}'.", nameof(secretEnvFdText));
            }

            args.Add("/bin/sh");
            args.Add("-c");
            args.Add(ShSecretEnvLoader);
            args.Add("agentsdk-env");
            args.Add(fd.ToString(CultureInfo.InvariantCulture));
        }

        args.Add(plan.ExecutablePath);
        foreach (string arg in plan.Arguments)
        {
            args.Add(arg);
        }
    }

    private static void ValidatePosixEnvName(string key)
    {
        if (string.IsNullOrEmpty(key) || !(char.IsAsciiLetter(key[0]) || key[0] == '_'))
        {
            throw new ArgumentException($"Invalid POSIX environment variable name '{key}'.", nameof(key));
        }

        for (int i = 1; i < key.Length; i++)
        {
            char c = key[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                throw new ArgumentException($"Invalid POSIX environment variable name '{key}'.", nameof(key));
            }
        }
    }
}
