using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Accounts;

/// <summary>
/// Probes Grok Build account quota utilization by invoking <c>grok usage --json</c>
/// through an <see cref="IProcessHost"/>.
/// </summary>
public sealed class GrokUsageQuotaProbe : IQuotaProbe
{
    private static readonly string[] s_usageArgs = ["usage", "--json"];

    private readonly IProcessHost _processHost;
    private readonly IAccountCredentialStore? _credentialStore;
    private readonly string _executablePath;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _timeout;
    private long _nextEpoch;

    /// <summary>
    /// Initializes a new instance of the <see cref="GrokUsageQuotaProbe"/> class.
    /// </summary>
    /// <param name="processHost">Process host used to execute the probe CLI.</param>
    /// <param name="credentialStore">Optional credential store supplying account auth material.</param>
    /// <param name="executablePath">Path or command name of the <c>grok</c> executable.</param>
    /// <param name="timeProvider">Optional clock used for event timestamps and timeouts.</param>
    /// <param name="timeout">Optional per-probe timeout (defaults to 15 seconds).</param>
    public GrokUsageQuotaProbe(
        IProcessHost processHost,
        IAccountCredentialStore? credentialStore = null,
        string executablePath = "grok",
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

        string tempRoot = AccountProbeHelpers.CreateIsolatedTempDirectory("grok-usage-probe");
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
        string grokHomeDir = Path.Combine(tempRoot, "grok-home");
        Directory.CreateDirectory(grokHomeDir);
        env["GROK_HOME"] = grokHomeDir;

        List<CredentialBinding> credentials = [];
        if (material is not null)
        {
            if (material.Kind == AccountAuthKind.ManagedProfileDirectory && !string.IsNullOrWhiteSpace(material.ProfileDirectory))
            {
                env["HOME"] = material.ProfileDirectory;
                env["GROK_HOME"] = material.ProfileDirectory;
            }
            else if (material.Kind == AccountAuthKind.ApiKey && !material.SecretBytes.IsEmpty)
            {
                credentials.Add(new CredentialBinding(
                    "grok-api-key",
                    "XAI_API_KEY",
                    CredentialDeliveryMode.EnvironmentValue,
                    material.SecretBytes));
            }
            else if (material.Kind == AccountAuthKind.StaticOAuthToken && !material.SecretBytes.IsEmpty)
            {
                credentials.Add(new CredentialBinding(
                    "grok-oauth-token",
                    "GROK_AUTH_TOKEN",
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
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            List<QuotaObservedEvent> events = [];
            ParseArrayProperty(doc.RootElement, "windows", provider, accountId, epoch, observedAtUtc, events);
            ParseArrayProperty(doc.RootElement, "buckets", provider, accountId, epoch, observedAtUtc, events);

            if (events.Count == 0 && TryCreateEvent(doc.RootElement, provider, accountId, epoch, observedAtUtc, 0, out QuotaObservedEvent? rootEvent))
            {
                events.Add(rootEvent!);
            }

            return events;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void ParseArrayProperty(
        JsonElement root,
        string propertyName,
        AgentProviderId provider,
        AccountId accountId,
        ulong epoch,
        DateTimeOffset observedAtUtc,
        List<QuotaObservedEvent> events)
    {
        if (!root.TryGetProperty(propertyName, out JsonElement array) || array.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object
                && TryCreateEvent(item, provider, accountId, epoch, observedAtUtc, events.Count, out QuotaObservedEvent? observed))
            {
                events.Add(observed!);
            }
        }
    }

    private static bool TryCreateEvent(
        JsonElement element,
        AgentProviderId provider,
        AccountId accountId,
        ulong epoch,
        DateTimeOffset observedAtUtc,
        int index,
        out QuotaObservedEvent? observed)
    {
        double? remainingFraction = AccountProbeHelpers.GetOptionalDouble(element, "remainingFraction");
        if (remainingFraction is null)
        {
            double? usedPercentage = AccountProbeHelpers.GetOptionalDouble(element, "usedPercentage");
            if (usedPercentage is { } used)
            {
                remainingFraction = 1.0 - (used / 100.0);
            }
        }

        if (remainingFraction is not { } remaining)
        {
            observed = null;
            return false;
        }

        string? window = AccountProbeHelpers.GetOptionalString(element, "window")
            ?? AccountProbeHelpers.GetOptionalString(element, "bucketId")
            ?? AccountProbeHelpers.GetOptionalString(element, "name");
        DateTimeOffset? resetsAtUtc = AccountProbeHelpers.GetOptionalTimestampUtc(element, "resetsAt")
            ?? AccountProbeHelpers.GetOptionalTimestampUtc(element, "resetTime");

        observed = AccountProbeHelpers.CreateQuotaEvent(
            provider,
            accountId,
            epoch,
            observedAtUtc,
            index,
            window,
            remaining,
            resetsAtUtc);
        return true;
    }
}
