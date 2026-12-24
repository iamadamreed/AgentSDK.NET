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
        List<CredentialBinding> credentials = [];

        if (material is not null)
        {
            if (material.Kind == AccountAuthKind.ManagedProfileDirectory && !string.IsNullOrWhiteSpace(material.ProfileDirectory))
            {
                env["HOME"] = material.ProfileDirectory;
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
        }

        return new AgentLaunchPlan
        {
            ExecutablePath = _executablePath,
            Arguments = s_usageArgs,
            WorkingDirectory = tempRoot,
            Environment = env,
            Credentials = credentials,
        };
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
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("models", out JsonElement models)
                || models.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            List<QuotaObservedEvent> events = [];
            foreach (JsonElement model in models.EnumerateArray())
            {
                AppendModelBuckets(model, provider, accountId, epoch, observedAtUtc, events);
            }

            return events;
        }
        catch (JsonException)
        {
            return [];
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
            if (bucket.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            double? remainingFraction = AccountProbeHelpers.GetOptionalDouble(bucket, "remainingFraction");
            if (remainingFraction is not { } remaining)
            {
                continue;
            }

            string? window = AccountProbeHelpers.GetOptionalString(bucket, "window")
                ?? AccountProbeHelpers.GetOptionalString(bucket, "bucketId");
            DateTimeOffset? resetTime = AccountProbeHelpers.GetOptionalTimestampUtc(bucket, "resetTime");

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
}
