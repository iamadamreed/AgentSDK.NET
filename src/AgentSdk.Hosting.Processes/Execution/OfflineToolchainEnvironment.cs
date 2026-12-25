using System.Collections.Frozen;
using AgentSdk.Hosting.Processes.Sandbox;

namespace AgentSdk.Hosting.Processes.Execution;

/// <summary>
/// Applies offline and telemetry opt-out environment variables for .NET 10/11, Node, Cargo, Go,
/// and Python toolchains cleanly across Linux, macOS, and Windows without overwriting secrets.
/// </summary>
public static class OfflineToolchainEnvironment
{
    /// <summary>
    /// Gets the default offline and telemetry opt-out environment variables.
    /// </summary>
    public static IReadOnlyDictionary<string, string> DefaultVariables { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true",
            ["DOTNET_SDK_VULNERABILITY_CHECK_DISABLE"] = "true",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["TESTINGPLATFORM_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false",
            ["DO_NOT_TRACK"] = "1",
            ["NPM_CONFIG_UPDATE_NOTIFIER"] = "false",
            ["NPM_CONFIG_AUDIT"] = "false",
            ["NPM_CONFIG_FUND"] = "false",
            ["NODE_USE_ENV_PROXY"] = "1",
            ["CARGO_NET_OFFLINE"] = "true",
            ["GOPROXY"] = "off",
            ["PIP_DISABLE_PIP_VERSION_CHECK"] = "1",
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Returns a new environment dictionary containing all entries from <paramref name="environment"/>
    /// plus <see cref="DefaultVariables"/>, never overwriting sensitive secret variables.
    /// </summary>
    /// <param name="environment">The source environment dictionary (not mutated).</param>
    /// <param name="preserveExisting">When <see langword="true"/>, existing non-secret values in <paramref name="environment"/> are preserved.</param>
    /// <returns>A new environment dictionary with offline toolchain presets applied.</returns>
    public static IReadOnlyDictionary<string, string> Apply(
        IReadOnlyDictionary<string, string> environment,
        bool preserveExisting = true)
    {
        ArgumentNullException.ThrowIfNull(environment);

        StringComparer comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        Dictionary<string, string> result = new(environment.Count + DefaultVariables.Count, comparer);
        foreach (KeyValuePair<string, string> entry in environment)
        {
            result[entry.Key] = entry.Value;
        }

        ApplyTo(result, preserveExisting);
        return result;
    }

    /// <summary>
    /// Applies <see cref="DefaultVariables"/> in place to <paramref name="environment"/>,
    /// never overwriting sensitive secret variables.
    /// </summary>
    /// <param name="environment">The target environment dictionary to update.</param>
    /// <param name="preserveExisting">When <see langword="true"/>, existing non-secret values in <paramref name="environment"/> are preserved.</param>
    public static void ApplyTo(
        IDictionary<string, string> environment,
        bool preserveExisting = true)
    {
        ArgumentNullException.ThrowIfNull(environment);

        foreach (KeyValuePair<string, string> entry in DefaultVariables)
        {
            if (LinuxBwrapSandboxBuilder.IsSensitiveEnvironmentVariable(entry.Key))
            {
                continue;
            }

            if (preserveExisting && environment.ContainsKey(entry.Key))
            {
                continue;
            }

            environment[entry.Key] = entry.Value;
        }
    }
}
