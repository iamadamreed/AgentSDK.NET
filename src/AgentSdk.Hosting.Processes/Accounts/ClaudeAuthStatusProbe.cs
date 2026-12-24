using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Accounts;

/// <summary>
/// Probes Claude Code account login status by invoking <c>claude auth status --json</c>
/// through an <see cref="IProcessHost"/>.
/// </summary>
public sealed class ClaudeAuthStatusProbe : IAccountAuthProbe
{
    private static readonly string[] s_statusArgs = ["auth", "status", "--json"];

    private readonly IProcessHost _processHost;
    private readonly IAccountCredentialStore? _credentialStore;
    private readonly string _executablePath;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _timeout;
    private long _nextEpoch;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClaudeAuthStatusProbe"/> class.
    /// </summary>
    /// <param name="processHost">Process host used to execute the probe CLI.</param>
    /// <param name="credentialStore">Optional credential store supplying account auth material.</param>
    /// <param name="executablePath">Path or command name of the <c>claude</c> executable.</param>
    /// <param name="timeProvider">Optional clock used for timeout handling.</param>
    /// <param name="timeout">Optional per-probe timeout (defaults to 15 seconds).</param>
    public ClaudeAuthStatusProbe(
        IProcessHost processHost,
        IAccountCredentialStore? credentialStore = null,
        string executablePath = "claude",
        TimeProvider? timeProvider = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(processHost);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);

        _processHost = processHost;
        _credentialStore = credentialStore;
        _executablePath = executablePath;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _timeout = timeout is { } value && value > TimeSpan.Zero ? value : AccountProbeHelpers.DefaultTimeout;
    }

    /// <inheritdoc />
    public async Task<AccountAuthStatus> ProbeAuthStatusAsync(
        AgentProviderId provider,
        AccountId accountId,
        CancellationToken ct = default)
    {
        AccountAuthMaterial? material = _credentialStore is null
            ? null
            : await _credentialStore.ResolveAsync(provider, accountId, ct).ConfigureAwait(false);

        string tempRoot = AccountProbeHelpers.CreateIsolatedTempDirectory("claude-auth-probe");
        try
        {
            AgentLaunchPlan plan = BuildLaunchPlan(tempRoot, material);
            ulong epoch = unchecked((ulong)Interlocked.Increment(ref _nextEpoch));
            (ProcessExitInfo? exitInfo, string stdout, bool timedOut, bool truncated, string? error) =
                await AccountProbeHelpers.RunProbeCommandAsync(
                    _processHost, epoch, plan, _timeProvider, _timeout, ct).ConfigureAwait(false);

            if (timedOut)
            {
                return new AccountAuthStatus(provider, accountId, LoggedIn: false, AuthMethod: null, ExpiresAtUtc: null, Detail: "Auth probe timed out.");
            }

            if (error is not null)
            {
                return new AccountAuthStatus(provider, accountId, LoggedIn: false, AuthMethod: null, ExpiresAtUtc: null, Detail: "Auth probe failed to launch.");
            }

            if (truncated)
            {
                return new AccountAuthStatus(provider, accountId, LoggedIn: false, AuthMethod: null, ExpiresAtUtc: null, Detail: "Auth probe output exceeded size limit.");
            }

            if (exitInfo is null || exitInfo.ExitCode != 0)
            {
                return new AccountAuthStatus(
                    provider,
                    accountId,
                    LoggedIn: false,
                    AuthMethod: null,
                    ExpiresAtUtc: null,
                    Detail: $"Auth probe exited with code {exitInfo?.ExitCode}.");
            }

            return ParseStatusJson(provider, accountId, stdout);
        }
        finally
        {
            AccountProbeHelpers.DeleteDirectoryQuietly(tempRoot);
        }
    }

    private AgentLaunchPlan BuildLaunchPlan(string tempRoot, AccountAuthMaterial? material)
    {
        Dictionary<string, string> env = AccountProbeHelpers.BuildBaseEnvironment(_executablePath, tempRoot);
        string claudeConfigDir = Path.Combine(tempRoot, "claude-config");
        Directory.CreateDirectory(claudeConfigDir);
        env["CLAUDE_CONFIG_DIR"] = claudeConfigDir;

        List<CredentialBinding> credentials = [];
        if (material is not null)
        {
            ApplyAuthMaterial(material, env, credentials);
        }

        return new AgentLaunchPlan
        {
            ExecutablePath = _executablePath,
            Arguments = s_statusArgs,
            WorkingDirectory = tempRoot,
            Environment = env,
            Credentials = credentials,
        };
    }

    private static void ApplyAuthMaterial(
        AccountAuthMaterial material,
        Dictionary<string, string> env,
        List<CredentialBinding> credentials)
    {
        if (material.Kind == AccountAuthKind.ManagedProfileDirectory && !string.IsNullOrWhiteSpace(material.ProfileDirectory))
        {
            env["CLAUDE_CONFIG_DIR"] = material.ProfileDirectory;
        }
        else if (material.Kind == AccountAuthKind.ApiKey && !material.SecretBytes.IsEmpty)
        {
            credentials.Add(new CredentialBinding(
                "anthropic-api-key",
                "ANTHROPIC_API_KEY",
                CredentialDeliveryMode.EnvironmentValue,
                material.SecretBytes));
        }
        else if (material.Kind == AccountAuthKind.StaticOAuthToken && !material.SecretBytes.IsEmpty)
        {
            if (material.PreferFileDescriptor)
            {
                credentials.Add(new CredentialBinding(
                    "claude-oauth-token",
                    "CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR",
                    CredentialDeliveryMode.FileDescriptor,
                    material.SecretBytes)
                {
                    FallbackValueEnvVar = "CLAUDE_CODE_OAUTH_TOKEN",
                });
            }
            else
            {
                credentials.Add(new CredentialBinding(
                    "claude-oauth-token",
                    "CLAUDE_CODE_OAUTH_TOKEN",
                    CredentialDeliveryMode.EnvironmentValue,
                    material.SecretBytes));
            }
        }

        AccountProbeHelpers.ApplyExtraEnvironment(env, material);
    }

    private static AccountAuthStatus ParseStatusJson(AgentProviderId provider, AccountId accountId, string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return new AccountAuthStatus(provider, accountId, LoggedIn: false, AuthMethod: null, ExpiresAtUtc: null, Detail: "Auth probe returned empty output.");
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(stdout);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new AccountAuthStatus(provider, accountId, LoggedIn: false, AuthMethod: null, ExpiresAtUtc: null, Detail: "Auth probe returned non-object JSON.");
            }

            bool loggedIn = AccountProbeHelpers.GetOptionalBoolean(doc.RootElement, "loggedIn") ?? false;
            string? authMethod = AccountProbeHelpers.GetOptionalString(doc.RootElement, "authMethod");
            DateTimeOffset? expiresAtUtc = AccountProbeHelpers.GetOptionalTimestampUtc(doc.RootElement, "loginExpiresAt");
            return new AccountAuthStatus(provider, accountId, loggedIn, authMethod, expiresAtUtc);
        }
        catch (JsonException)
        {
            return new AccountAuthStatus(provider, accountId, LoggedIn: false, AuthMethod: null, ExpiresAtUtc: null, Detail: "Auth probe returned invalid JSON.");
        }
    }
}
