using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Cross-OS sandbox policy validation and environment partitioning helpers shared across
/// Linux Bubblewrap, macOS Seatbelt, and <see cref="SandboxedProcessHost"/>.
/// </summary>
internal static class SandboxPolicyHelpers
{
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

    internal static void ValidateContainerRuntimeSockets(SandboxPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.AllowContainerRuntimeSockets)
        {
            return;
        }

        ValidateSocketList(policy.ExtraReadOnlyPaths, nameof(policy.ExtraReadOnlyPaths));
        ValidateSocketList(policy.ExtraWritablePaths, nameof(policy.ExtraWritablePaths));
    }

    internal static bool IsSensitiveEnvironmentVariable(string envVarName)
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

    internal static (IReadOnlyDictionary<string, string> SafeEnvironment, IReadOnlyDictionary<string, string> SensitiveEnvironment)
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
}
