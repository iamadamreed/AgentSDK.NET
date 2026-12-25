using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Accounts;

/// <summary>
/// Probes Antigravity account quota utilization by invoking <c>agy usage --json</c>
/// through an <see cref="IProcessHost"/>.
/// </summary>
public sealed class AntigravityUsageQuotaProbe : IQuotaProbe
{
    private const string ForceFileTokenStorageEnvVar = "AGY_CLI_FORCE_FILE_TOKEN_STORAGE";
    private const string LegacyTokenFileName = "antigravity-oauth-token";
    private const string UnifiedTokenFileName = "antigravity-oauth-token-unified";
    private const string UnifiedSessionMarkerFileName = "antigravity-unified-session";

    private static readonly string[] s_usageArgs = ["usage", "--json"];

    private readonly IProcessHost _processHost;
    private readonly IAccountCredentialStore? _credentialStore;
    private readonly string _executablePath;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _timeout;
    private long _nextEpoch;

    /// <summary>
    /// Initializes a new instance of the <see cref="AntigravityUsageQuotaProbe"/> class.
    /// </summary>
    /// <param name="processHost">Process host used to execute the probe CLI.</param>
    /// <param name="credentialStore">Optional credential store supplying account auth material.</param>
    /// <param name="executablePath">Path or command name of the <c>agy</c> executable.</param>
    /// <param name="timeProvider">Optional clock used for event timestamps and timeouts.</param>
    /// <param name="timeout">Optional per-probe timeout (defaults to 15 seconds).</param>
    public AntigravityUsageQuotaProbe(
        IProcessHost processHost,
        IAccountCredentialStore? credentialStore = null,
        string executablePath = "agy",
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
    public async Task<IReadOnlyList<QuotaObservedEvent>> ProbeQuotaAsync(
        AgentProviderId provider,
        AccountId accountId,
        CancellationToken ct = default)
    {
        AccountAuthMaterial? material = _credentialStore is null
            ? null
            : await _credentialStore.ResolveAsync(provider, accountId, ct).ConfigureAwait(false);

        string tempRoot = AccountProbeHelpers.CreateIsolatedTempDirectory("agy-usage-probe");
        try
        {
            AgentLaunchPlan plan = BuildLaunchPlan(tempRoot, material);
            ulong epoch = unchecked((ulong)Interlocked.Increment(ref _nextEpoch));
            (ProcessExitInfo? exitInfo, string stdout, bool timedOut, bool truncated, string? error) =
                await AccountProbeHelpers.RunProbeCommandAsync(
                    _processHost, epoch, plan, _timeProvider, _timeout, ct).ConfigureAwait(false);

            if (timedOut || truncated || error is not null || exitInfo is null || exitInfo.ExitCode != 0)
            {
                return [];
            }

            return ParseUsageJson(provider, accountId, epoch, _timeProvider.GetUtcNow(), stdout);
        }
        finally
        {
            AccountProbeHelpers.DeleteDirectoryQuietly(tempRoot);
        }
    }

    private AgentLaunchPlan BuildLaunchPlan(string tempRoot, AccountAuthMaterial? material)
    {
        Dictionary<string, string> env = AccountProbeHelpers.BuildBaseEnvironment(_executablePath, tempRoot);
        env[ForceFileTokenStorageEnvVar] = "1";
        List<CredentialBinding> credentials = [];
        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles = new(StringComparer.Ordinal);

        if (material is not null)
        {
            if (material.Kind == AccountAuthKind.ManagedProfileDirectory && !string.IsNullOrWhiteSpace(material.ProfileDirectory))
            {
                env["HOME"] = Path.GetFullPath(material.ProfileDirectory);
            }
            else if (material.Kind == AccountAuthKind.AuthFile && !material.SecretBytes.IsEmpty)
            {
                StageOAuthTokenFiles(env["HOME"], material.SecretBytes, preLaunchFiles);
            }
            else if ((material.Kind is AccountAuthKind.ApiKey or AccountAuthKind.StaticOAuthToken)
                && !material.SecretBytes.IsEmpty)
            {
                credentials.Add(new CredentialBinding(
                    "antigravity-credential",
                    "GEMINI_API_KEY",
                    CredentialDeliveryMode.EnvironmentValue,
                    material.SecretBytes));
            }

            AccountProbeHelpers.ApplyExtraEnvironment(env, material);
            env[ForceFileTokenStorageEnvVar] = "1";
        }

        return new AgentLaunchPlan
        {
            ExecutablePath = _executablePath,
            Arguments = s_usageArgs,
            WorkingDirectory = tempRoot,
            Environment = env,
            PreLaunchFiles = preLaunchFiles,
            Credentials = credentials,
        };
    }

    private static void StageOAuthTokenFiles(
        string homeDir,
        ReadOnlyMemory<byte> secretBytes,
        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles)
    {
        string geminiDir = Path.Combine(Path.GetFullPath(homeDir), ".gemini");
        string cliDir = Path.Combine(geminiDir, "antigravity-cli");
        preLaunchFiles[Path.Combine(cliDir, LegacyTokenFileName)] = secretBytes;

        if (IsUnifiedOAuthDocument(secretBytes))
        {
            preLaunchFiles[Path.Combine(cliDir, UnifiedTokenFileName)] = secretBytes;
            preLaunchFiles[Path.Combine(geminiDir, UnifiedSessionMarkerFileName)] = ReadOnlyMemory<byte>.Empty;
        }
    }

    private static bool IsUnifiedOAuthDocument(ReadOnlyMemory<byte> secretBytes)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(secretBytes);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("unified", out JsonElement unified)
                && unified.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static List<QuotaObservedEvent> ParseUsageJson(
        AgentProviderId provider,
        AccountId accountId,
        ulong epoch,
        DateTimeOffset observedAtUtc,
        string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return [];
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(stdout);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            List<QuotaObservedEvent> events = [];
            if (doc.RootElement.TryGetProperty("command", out JsonElement command)
                && command.ValueKind == JsonValueKind.Object
                && command.TryGetProperty("data", out JsonElement data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("groups", out JsonElement groups)
                && groups.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement group in groups.EnumerateArray())
                {
                    AppendGroupBuckets(group, provider, accountId, epoch, observedAtUtc, events);
                }

                return events;
            }

            if (doc.RootElement.TryGetProperty("models", out JsonElement models)
                && models.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement model in models.EnumerateArray())
                {
                    AppendModelBuckets(model, provider, accountId, epoch, observedAtUtc, events);
                }
            }

            return events;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void AppendGroupBuckets(
        JsonElement group,
        AgentProviderId provider,
        AccountId accountId,
        ulong epoch,
        DateTimeOffset observedAtUtc,
        List<QuotaObservedEvent> events)
    {
        if (group.ValueKind != JsonValueKind.Object
            || !group.TryGetProperty("buckets", out JsonElement buckets)
            || buckets.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        string? groupName = AccountProbeHelpers.GetOptionalString(group, "name");
        foreach (JsonElement bucket in buckets.EnumerateArray())
        {
            AppendSingleBucket(bucket, groupName, provider, accountId, epoch, observedAtUtc, events);
        }
    }

    private static void AppendModelBuckets(
        JsonElement model,
        AgentProviderId provider,
        AccountId accountId,
        ulong epoch,
        DateTimeOffset observedAtUtc,
        List<QuotaObservedEvent> events)
    {
        if (model.ValueKind != JsonValueKind.Object
            || !model.TryGetProperty("buckets", out JsonElement buckets)
            || buckets.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement bucket in buckets.EnumerateArray())
        {
            AppendSingleBucket(bucket, groupName: null, provider, accountId, epoch, observedAtUtc, events);
        }
    }

    private static void AppendSingleBucket(
        JsonElement bucket,
        string? groupName,
        AgentProviderId provider,
        AccountId accountId,
        ulong epoch,
        DateTimeOffset observedAtUtc,
        List<QuotaObservedEvent> events)
    {
        if (bucket.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        double? remainingFraction = AccountProbeHelpers.GetOptionalDouble(bucket, "remaining_fraction")
            ?? AccountProbeHelpers.GetOptionalDouble(bucket, "remainingFraction");
        if (remainingFraction is not { } remaining)
        {
            return;
        }

        string? rawWindow = AccountProbeHelpers.GetOptionalString(bucket, "window")
            ?? AccountProbeHelpers.GetOptionalString(bucket, "bucketId")
            ?? AccountProbeHelpers.GetOptionalString(bucket, "id")
            ?? AccountProbeHelpers.GetOptionalString(bucket, "name");
        string? window = string.IsNullOrWhiteSpace(groupName) || string.IsNullOrWhiteSpace(rawWindow)
            ? rawWindow ?? groupName
            : $"{groupName}:{rawWindow}";
        DateTimeOffset? resetTime = AccountProbeHelpers.GetOptionalTimestampUtc(bucket, "reset_time")
            ?? AccountProbeHelpers.GetOptionalTimestampUtc(bucket, "resetTime");

        events.Add(AccountProbeHelpers.CreateQuotaEvent(
            provider,
            accountId,
            epoch,
            observedAtUtc,
            events.Count,
            window,
            remaining,
            resetTime));
    }
}
