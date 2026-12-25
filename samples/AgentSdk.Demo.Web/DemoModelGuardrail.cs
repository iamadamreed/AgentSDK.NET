using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Demo.Web;

/// <summary>
/// Restricts live demo sessions to approved lowest-quota subscription models at <see cref="ReasoningEffort.Low"/>
/// and stages host auth files byte-for-byte with strict permissions without reading contents.
/// </summary>
internal static class DemoModelGuardrail
{
    public const ReasoningEffort RequiredEffort = ReasoningEffort.Low;

    private static readonly ProviderPolicy[] s_policies =
    [
        new(
            AgentProviderId.Antigravity,
            "Antigravity",
            "agy",
            "gemini-helium",
            ["gemini-helium", "gemini-4-hydrogen"],
            Path.Combine(".gemini", "antigravity-cli", "antigravity-oauth-token"),
            Path.Combine("home", ".gemini", "antigravity-cli", "antigravity-oauth-token")),
        new(
            AgentProviderId.Grok,
            "Grok Build",
            "grok",
            "grok-4.5",
            ["grok-4.5"],
            Path.Combine(".grok", "auth.json"),
            Path.Combine("grok-home", "auth.json")),
        new(
            AgentProviderId.Claude,
            "Claude Code",
            "claude",
            "haiku",
            ["haiku", "claude-haiku-5-5", "claude-haiku-4-5"],
            Path.Combine(".claude", ".credentials.json"),
            Path.Combine("claude", ".credentials.json")),
    ];

    public static IReadOnlyList<ProviderReadinessDto> ProbeProviders()
    {
        string homeDir = GetUserHomeDirectory();
        List<ProviderReadinessDto> results = new(s_policies.Length);

        foreach (ProviderPolicy policy in s_policies)
        {
            bool cliFound = TryFindExecutable(policy.Provider, policy.ExecutableName);
            string hostAuthPath = Path.Combine(homeDir, policy.HostRelativeAuthPath);
            bool authPresent = File.Exists(hostAuthPath);
            string? note = !cliFound
                ? $"CLI '{policy.ExecutableName}' not found on PATH."
                : !authPresent
                    ? "Host auth file not present."
                    : null;

            results.Add(new ProviderReadinessDto(
                policy.Provider.Value,
                policy.DisplayName,
                policy.DefaultModel,
                "low",
                cliFound,
                authPresent,
                cliFound && authPresent,
                note));
        }

        return results;
    }

    public static string GetDefaultModel(AgentProviderId provider) =>
        GetPolicy(provider).DefaultModel;

    public static void ValidateOrThrow(
        AgentProviderId provider,
        string? model,
        ReasoningEffort? effort)
    {
        ProviderPolicy policy = GetPolicy(provider);

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException(
                $"Demo session for '{provider}' requires an approved low-quota model.");
        }

        string trimmed = model.Trim();
        if (!policy.AllowedModels.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
        {
            string allowed = string.Join(", ", policy.AllowedModels);
            throw new InvalidOperationException(
                $"Model '{trimmed}' is blocked by the demo quota guardrail for '{provider}'. Allowed: [{allowed}].");
        }

        if (effort != RequiredEffort)
        {
            throw new InvalidOperationException(
                $"Demo session for '{provider}' requires ReasoningEffort.Low, got '{effort?.ToString() ?? "null"}'.");
        }
    }

    public static bool StageIsolatedAuthFile(
        AgentProviderId provider,
        string stateDir,
        SessionId sessionId)
    {
        ProviderPolicy policy = GetPolicy(provider);
        string hostAuthPath = Path.Combine(GetUserHomeDirectory(), policy.HostRelativeAuthPath);
        if (!File.Exists(hostAuthPath))
        {
            return false;
        }

        string destinationPath = Path.Combine(
            stateDir,
            sessionId.Value,
            "config",
            policy.IsolatedRelativeAuthPath);

        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        // Byte-for-byte copy only; never read, parse, log, or expose credential contents.
        File.Copy(hostAuthPath, destinationPath, overwrite: true);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                destinationPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return true;
    }

    public static IHarnessDriver CreateDriver(AgentProviderId provider, TimeProvider timeProvider)
    {
        if (provider == AgentProviderId.Claude)
        {
            return new ClaudeHarnessDriver(timeProvider: timeProvider);
        }

        if (provider == AgentProviderId.Antigravity)
        {
            return new AntigravityHarnessDriver(timeProvider: timeProvider);
        }

        if (provider == AgentProviderId.Grok)
        {
            return new GrokHarnessDriver(timeProvider: timeProvider);
        }

        throw new InvalidOperationException($"Unsupported demo provider '{provider}'.");
    }

    public static bool IsClaudeAuthExpired(string diagnostics) =>
        diagnostics.Contains("oauth", StringComparison.OrdinalIgnoreCase)
        || diagnostics.Contains("expired", StringComparison.OrdinalIgnoreCase)
        || diagnostics.Contains("not logged in", StringComparison.OrdinalIgnoreCase)
        || diagnostics.Contains("invalid authentication", StringComparison.OrdinalIgnoreCase)
        || diagnostics.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
        || diagnostics.Contains("401", StringComparison.Ordinal);

    private static ProviderPolicy GetPolicy(AgentProviderId provider)
    {
        foreach (ProviderPolicy policy in s_policies)
        {
            if (policy.Provider == provider)
            {
                return policy;
            }
        }

        throw new InvalidOperationException($"Unsupported demo provider '{provider}'.");
    }

    private static bool TryFindExecutable(AgentProviderId provider, string executableName)
    {
        try
        {
            _ = ExecutableResolver.Resolve(provider, executableName);
            return true;
        }
        catch (CliNotFoundException)
        {
            return false;
        }
    }

    private static string GetUserHomeDirectory()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            return profile;
        }

        string? envHome = Environment.GetEnvironmentVariable("HOME");
        return !string.IsNullOrWhiteSpace(envHome)
            ? envHome
            : throw new InvalidOperationException("Unable to determine user home directory.");
    }

    private sealed record ProviderPolicy(
        AgentProviderId Provider,
        string DisplayName,
        string ExecutableName,
        string DefaultModel,
        string[] AllowedModels,
        string HostRelativeAuthPath,
        string IsolatedRelativeAuthPath);
}
