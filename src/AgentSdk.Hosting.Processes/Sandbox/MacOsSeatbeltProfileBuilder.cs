using System.Globalization;
using System.Text;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Probes macOS Seatbelt (<c>sandbox-exec</c>) availability and emits deny-by-default SBPL profiles
/// with deny-after-allow protections for Git metadata and host credential stores.
/// </summary>
public static class MacOsSeatbeltProfileBuilder
{
    private const string BackendName = "seatbelt";
    private const string SandboxExecPath = "/usr/bin/sandbox-exec";

    private static readonly string[] s_hostCredentialSubdirs =
    [
        ".ssh",
        ".aws",
        ".gnupg",
        ".kube",
        ".claude",
        ".gemini",
        ".grok",
    ];

    /// <summary>
    /// Checks whether <c>/usr/bin/sandbox-exec</c> is present on this host.
    /// </summary>
    /// <param name="fileExists">Optional file existence predicate for deterministic testing.</param>
    /// <returns>The preflight availability report.</returns>
    public static SandboxPreflightResult CheckPreflight(Func<string, bool>? fileExists = null)
    {
        Func<string, bool> exists = fileExists ?? File.Exists;
        if (!exists(SandboxExecPath))
        {
            return new SandboxPreflightResult(
                IsAvailable: false,
                Backend: BackendName,
                FailureReason: $"macOS Seatbelt executable ('{SandboxExecPath}') was not found.");
        }

        return new SandboxPreflightResult(IsAvailable: true, Backend: BackendName);
    }

    /// <summary>
    /// Generates an SBPL profile string enforcing <paramref name="policy"/> for <paramref name="plan"/>.
    /// </summary>
    /// <param name="plan">The child launch plan.</param>
    /// <param name="policy">The sandbox isolation policy.</param>
    /// <param name="hostHomeDirectory">Optional host user home directory whose credential stores are explicitly denied.</param>
    /// <returns>A complete <c>(version 1)</c> Seatbelt profile string.</returns>
    public static string BuildProfile(AgentLaunchPlan plan, SandboxPolicy policy, string? hostHomeDirectory) =>
        BuildProfile(plan, policy, hostHomeDirectory, protectedPaths: null);

    /// <summary>
    /// Generates an SBPL profile string enforcing <paramref name="policy"/> for <paramref name="plan"/>,
    /// including write/unlink protections for optional <paramref name="protectedPaths"/>.
    /// </summary>
    /// <param name="plan">The child launch plan.</param>
    /// <param name="policy">The sandbox isolation policy.</param>
    /// <param name="hostHomeDirectory">Optional host user home directory whose credential stores are explicitly denied.</param>
    /// <param name="protectedPaths">Optional protected file or directory paths pinned against write and ancestor rename.</param>
    /// <returns>A complete <c>(version 1)</c> Seatbelt profile string.</returns>
    public static string BuildProfile(
        AgentLaunchPlan plan,
        SandboxPolicy policy,
        string? hostHomeDirectory = null,
        IReadOnlyList<string>? protectedPaths = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(policy);
        LinuxBwrapSandboxBuilder.ValidateContainerRuntimeSockets(policy);

        StringBuilder sb = new(1536);
        AppendBaseAllows(sb);
        AppendFilesystemAllows(sb, plan, policy, hostHomeDirectory);
        AppendNetworkRules(sb, policy);
        AppendDenyAfterAllowRules(sb, plan, policy, hostHomeDirectory, protectedPaths);
        return sb.ToString();
    }

    internal static string CanonicalizeMacPath(string path)
    {
        RejectLineBreaksOrNull(path, nameof(path));
        string normalized = NormalizePosixOrHostPath(path);
        if (OperatingSystem.IsWindows() && path.StartsWith('/'))
        {
            return normalized;
        }

        try
        {
            FileSystemInfo? resolved = Directory.Exists(normalized)
                ? Directory.ResolveLinkTarget(normalized, returnFinalTarget: true)
                : File.Exists(normalized)
                    ? File.ResolveLinkTarget(normalized, returnFinalTarget: true)
                    : null;

            if (resolved is not null)
            {
                normalized = TrimTrailingSlash(Path.GetFullPath(resolved.FullName));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }

        if (MatchesRootPrefix(normalized, "/var"))
        {
            return string.Concat("/private", normalized);
        }

        if (MatchesRootPrefix(normalized, "/tmp"))
        {
            return string.Concat("/private", normalized);
        }

        if (MatchesRootPrefix(normalized, "/etc"))
        {
            return string.Concat("/private", normalized);
        }

        return normalized;
    }

    internal static string EscapeSbplString(string value)
    {
        RejectLineBreaksOrNull(value, nameof(value));
        return value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    private static void AppendBaseAllows(StringBuilder sb)
    {
        sb.AppendLine("(version 1)");
        sb.AppendLine("(deny default)");
        sb.AppendLine("(allow process-exec)");
        sb.AppendLine("(allow process-fork)");
        sb.AppendLine("(allow signal (target self))");
        sb.AppendLine("(allow sysctl-read)");
        sb.AppendLine("(allow mach-lookup (global-name \"com.apple.system.logger\"))");
        sb.AppendLine("(allow file-read-metadata)");
        sb.AppendLine("(allow file-read*");
        sb.AppendLine("  (literal \"/\")");
        sb.AppendLine("  (subpath \"/System\")");
        sb.AppendLine("  (subpath \"/usr\")");
        sb.AppendLine("  (subpath \"/bin\")");
        sb.AppendLine("  (subpath \"/sbin\")");
        sb.AppendLine("  (subpath \"/Library\")");
        sb.AppendLine("  (subpath \"/opt/homebrew\")");
        sb.AppendLine("  (subpath \"/dev\")");
        sb.AppendLine("  (subpath \"/private/etc\")");
        sb.AppendLine("  (literal \"/etc\")");
        sb.AppendLine("  (literal \"/var\")");
        sb.AppendLine("  (literal \"/tmp\"))");
        sb.AppendLine("(allow file-write*");
        sb.AppendLine("  (literal \"/dev/null\")");
        sb.AppendLine("  (literal \"/dev/stdout\")");
        sb.AppendLine("  (literal \"/dev/stderr\")");
        sb.AppendLine("  (literal \"/dev/tty\"))");
    }

    private static void AppendFilesystemAllows(
        StringBuilder sb,
        AgentLaunchPlan plan,
        SandboxPolicy policy,
        string? hostHomeDirectory)
    {
        List<string> readPaths = [];
        List<string> writePaths = [];

        AddPathVariants(plan.WorkingDirectory, writePaths);
        AddPathVariants(plan.WorkingDirectory, readPaths);

        if (plan.Environment.TryGetValue("TMPDIR", out string? tmpDir) && !string.IsNullOrWhiteSpace(tmpDir))
        {
            AddPathVariants(tmpDir, writePaths);
            AddPathVariants(tmpDir, readPaths);
        }

        foreach (string extraWrite in policy.ExtraWritablePaths)
        {
            if (!string.IsNullOrWhiteSpace(extraWrite))
            {
                AddPathVariants(extraWrite, writePaths);
                AddPathVariants(extraWrite, readPaths);
            }
        }

        foreach (string extraRead in policy.ExtraReadOnlyPaths)
        {
            if (!string.IsNullOrWhiteSpace(extraRead))
            {
                AddPathVariants(extraRead, readPaths);
            }
        }

        if (plan.Environment.TryGetValue("HOME", out string? childHome) && !string.IsNullOrWhiteSpace(childHome))
        {
            string canonicalChildHome = CanonicalizeMacPath(childHome);
            string? canonicalHostHome = string.IsNullOrWhiteSpace(hostHomeDirectory)
                ? null
                : CanonicalizeMacPath(hostHomeDirectory);

            if (canonicalHostHome is null
                || !string.Equals(canonicalChildHome, canonicalHostHome, StringComparison.Ordinal))
            {
                AddPathVariants(childHome, readPaths);
            }
        }

        AppendSubpathRule(sb, "allow file-read*", readPaths);
        AppendSubpathRule(sb, "allow file-write*", writePaths);
    }

    private static void AppendNetworkRules(StringBuilder sb, SandboxPolicy policy)
    {
        sb.AppendLine("(deny network-outbound)");
        sb.AppendLine("(deny network-inbound)");

        if (policy.NetworkMode == SandboxNetworkMode.LoopbackOnly)
        {
            if (policy.AllowedLoopbackPorts.Count > 0)
            {
                AppendLoopbackPorts(sb, policy.AllowedLoopbackPorts);
            }

            return;
        }

        if (policy.NetworkMode == SandboxNetworkMode.ProxySocketAllowlist)
        {
            if (!string.IsNullOrWhiteSpace(policy.ProxySocketPath))
            {
                string escaped = EscapeSbplString(CanonicalizeMacPath(policy.ProxySocketPath));
                sb.AppendLine(CultureInfo.InvariantCulture, $"(allow network-outbound (remote unix-socket (path-literal \"{escaped}\")))");
                return;
            }

            AppendLoopbackPorts(sb, policy.AllowedLoopbackPorts);
        }
    }

    private static void AppendLoopbackPorts(StringBuilder sb, IReadOnlyList<int> ports)
    {
        foreach (int port in ports)
        {
            if (port is <= 0 or > 65535)
            {
                throw new ArgumentOutOfRangeException(nameof(ports), port, "Loopback port must be between 1 and 65535.");
            }

            sb.AppendLine(CultureInfo.InvariantCulture, $"(allow network-outbound (remote ip \"localhost:{port}\"))");
        }
    }

    private static void AppendDenyAfterAllowRules(
        StringBuilder sb,
        AgentLaunchPlan plan,
        SandboxPolicy policy,
        string? hostHomeDirectory,
        IReadOnlyList<string>? protectedPaths)
    {
        // Deny risky macOS desktop/keychain IPC and launcher binaries.
        sb.AppendLine("(deny mach-lookup (global-name-prefix \"com.apple.coreservices.\"))");
        sb.AppendLine("(deny process-exec (literal \"/usr/bin/security\"))");
        sb.AppendLine("(deny process-exec (literal \"/usr/bin/open\"))");

        List<string> unlinkProtectedAncestors = [];

        if (policy.ReadOnlyGitMetadata)
        {
            AppendGitMetadataDenies(sb, plan.WorkingDirectory, unlinkProtectedAncestors);
        }

        AppendWriteProtectedPaths(sb, policy.ExtraReadOnlyPaths, unlinkProtectedAncestors);
        if (protectedPaths is not null)
        {
            AppendWriteProtectedPaths(sb, protectedPaths, unlinkProtectedAncestors);
        }

        List<string> deniedReadWrite = [];
        if (!string.IsNullOrWhiteSpace(hostHomeDirectory))
        {
            List<string> homeVariants = [];
            AddPathVariants(hostHomeDirectory, homeVariants);
            foreach (string home in homeVariants)
            {
                foreach (string subdir in s_hostCredentialSubdirs)
                {
                    AddUnique(deniedReadWrite, string.Concat(home, "/", subdir));
                }
            }
        }

        foreach (string denied in policy.DeniedReadPaths)
        {
            if (!string.IsNullOrWhiteSpace(denied))
            {
                List<string> deniedVariants = [];
                AddPathVariants(denied, deniedVariants);
                foreach (string variant in deniedVariants)
                {
                    AddUnique(deniedReadWrite, variant);
                    AddAncestorDirectories(variant, unlinkProtectedAncestors);
                }
            }
        }

        foreach (string deniedPath in deniedReadWrite)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"(deny file-read* file-write* (subpath \"{EscapeSbplString(deniedPath)}\"))");
        }

        foreach (string ancestor in unlinkProtectedAncestors)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"(deny file-write-unlink (literal \"{EscapeSbplString(ancestor)}\"))");
        }
    }

    private static void AppendGitMetadataDenies(
        StringBuilder sb,
        string workingDirectory,
        List<string> unlinkProtectedAncestors)
    {
        List<string> workdirVariants = [];
        AddPathVariants(workingDirectory, workdirVariants);
        foreach (string variant in workdirVariants)
        {
            string gitPath = string.Concat(variant, "/.git");
            sb.AppendLine(CultureInfo.InvariantCulture, $"(deny file-write* (subpath \"{EscapeSbplString(gitPath)}\"))");
            AddUnique(unlinkProtectedAncestors, gitPath);
            AddAncestorDirectories(gitPath, unlinkProtectedAncestors);

            // Block APFS case-insensitive variants such as .GIT/config.
            string escapedRegexRoot = EscapeSbplRegex(variant);
            sb.AppendLine(CultureInfo.InvariantCulture, $"(deny file-write* (regex #\"^{escapedRegexRoot}/\\.[gG][iI][tT](/.*)?$\"))");
        }
    }

    private static void AppendWriteProtectedPaths(
        StringBuilder sb,
        IReadOnlyList<string> paths,
        List<string> unlinkProtectedAncestors)
    {
        foreach (string rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            List<string> variants = [];
            AddPathVariants(rawPath, variants);
            foreach (string variant in variants)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"(deny file-write* (subpath \"{EscapeSbplString(variant)}\"))");
                AddUnique(unlinkProtectedAncestors, variant);
                AddAncestorDirectories(variant, unlinkProtectedAncestors);
            }
        }
    }

    private static void AddAncestorDirectories(string path, List<string> target)
    {
        string normalized = TrimTrailingSlash(path);
        while (normalized.Length > 1)
        {
            int slash = normalized.LastIndexOf('/');
            if (slash <= 0)
            {
                break;
            }

            normalized = normalized[..slash];
            AddUnique(target, normalized);
        }
    }

    private static void AppendSubpathRule(StringBuilder sb, string operation, List<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        sb.Append('(').Append(operation);
        foreach (string path in paths)
        {
            sb.AppendLine();
            sb.Append(CultureInfo.InvariantCulture, $"  (subpath \"{EscapeSbplString(path)}\")");
        }

        sb.AppendLine(")");
    }

    private static void AddPathVariants(string rawPath, List<string> target)
    {
        RejectLineBreaksOrNull(rawPath, nameof(rawPath));
        string normalized = NormalizePosixOrHostPath(rawPath);
        string canonical = CanonicalizeMacPath(rawPath);
        AddUnique(target, canonical);
        AddUnique(target, normalized);
    }

    private static string NormalizePosixOrHostPath(string path) =>
        OperatingSystem.IsWindows() && path.StartsWith('/')
            ? TrimTrailingSlash(path)
            : TrimTrailingSlash(Path.GetFullPath(path));

    private static void AddUnique(List<string> list, string value)
    {
        foreach (string existing in list)
        {
            if (string.Equals(existing, value, StringComparison.Ordinal))
            {
                return;
            }
        }

        list.Add(value);
    }

    private static string TrimTrailingSlash(string path)
    {
        string normalized = path.Replace('\\', '/');
        while (normalized.Length > 1 && normalized[^1] == '/')
        {
            normalized = normalized[..^1];
        }

        return normalized;
    }

    private static bool MatchesRootPrefix(string path, string root) =>
        string.Equals(path, root, StringComparison.Ordinal)
        || (path.Length > root.Length
            && path.StartsWith(root, StringComparison.Ordinal)
            && path[root.Length] == '/');

    private static string EscapeSbplRegex(string value)
    {
        RejectLineBreaksOrNull(value, nameof(value));
        StringBuilder sb = new(value.Length + 8);
        foreach (char c in value)
        {
            if (c is '\\' or '.' or '^' or '$' or '*' or '+' or '?' or '(' or ')' or '[' or ']' or '{' or '}' or '|' or '"')
            {
                sb.Append('\\');
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static void RejectLineBreaksOrNull(string value, string paramName)
    {
        if (value.Contains('\0', StringComparison.Ordinal)
            || value.Contains('\r', StringComparison.Ordinal)
            || value.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException("SBPL paths and values must not contain NUL, CR, or LF characters.", paramName);
        }
    }
}
