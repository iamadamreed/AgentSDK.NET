using System.Collections.Concurrent;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.WorkQueue;

namespace AgentSdk.Nats.Queue;

internal sealed class WorkItemMatcher(
    NatsWorkerRegistry workerRegistry,
    ICrashLoopBreaker? crashLoopBreaker)
{
    private readonly ConcurrentDictionary<string, string> _providerCircuitKeys = new(StringComparer.Ordinal);

    internal readonly record struct ProviderAccountKey(string Provider, string AccountId);

    internal readonly record struct WorkMatchResult(bool Matched, AgentProviderId? AssignedProvider, bool WasAffinityFailover)
    {
        public static WorkMatchResult NoMatch => new(false, null, false);
    }

    public async Task<WorkMatchResult> TryMatchWorkerAsync(
        NatsWorkItemEnvelope envelope,
        WorkerCapabilityAdvertisement worker,
        ConcurrentDictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now,
        CancellationToken ct)
    {
        WorkItem item = envelope.Item;
        bool wasAffinityFailover = item.RoutingMode != RoutingMode.StrictHost && envelope.OriginalPreferredWorkerId is not null;

        if (item.RoutingMode == RoutingMode.StrictHost)
        {
            if (item.PreferredWorkerId is not { } strictWorkerId || strictWorkerId != worker.WorkerId)
            {
                return WorkMatchResult.NoMatch;
            }
        }
        else if (item.RoutingMode == RoutingMode.HostAffinity && item.PreferredWorkerId is { } preferredWorkerId)
        {
            if (preferredWorkerId != worker.WorkerId)
            {
                NatsWorkerHeartbeatRecord? preferred = await workerRegistry
                    .GetWorkerAsync(preferredWorkerId, ct)
                    .ConfigureAwait(false);
                if (preferred is not null && preferred.Advertisement.HeartbeatExpiresAtUtc > now)
                {
                    return WorkMatchResult.NoMatch;
                }

                wasAffinityFailover = true;
            }
        }

        if (!ContainsAllOrdinal(worker.PlacementTags, item.PlacementTags)
            || !ContainsAllOrdinal(worker.HostCapabilities, item.RequiredHostCapabilities))
        {
            return WorkMatchResult.NoMatch;
        }

        if (item.RequiredToolchains.Count > 0
            && !WorkerToolchainProbe.SatisfiesAll(worker.InstalledToolchains, item.RequiredToolchains))
        {
            return WorkMatchResult.NoMatch;
        }

        if (!TryMatchProvider(item, worker, quotas, now, out AgentProviderId? assignedProvider))
        {
            return WorkMatchResult.NoMatch;
        }

        return new WorkMatchResult(Matched: true, assignedProvider, wasAffinityFailover);
    }

    private bool TryMatchProvider(
        WorkItem item,
        WorkerCapabilityAdvertisement worker,
        ConcurrentDictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now,
        out AgentProviderId? assignedProvider)
    {
        assignedProvider = null;

        AccountId? pinnedAccount = item.PreferredAccountId;
        if (pinnedAccount is { } acct && worker.ThrottledAccounts.Contains(acct))
        {
            return false;
        }

        bool hasExplicitConstraint = item.RequiredProvider is not null || item.FallbackProviders.Count > 0;
        if (hasExplicitConstraint)
        {
            if (item.RequiredProvider is { } required && CanRunProvider(required, pinnedAccount, worker, quotas, now))
            {
                assignedProvider = required;
                return true;
            }

            foreach (AgentProviderId fallback in item.FallbackProviders)
            {
                if (CanRunProvider(fallback, pinnedAccount, worker, quotas, now))
                {
                    assignedProvider = fallback;
                    return true;
                }
            }

            return false;
        }

        if (worker.SupportedProviders.Count == 0)
        {
            return pinnedAccount is null || !IsAccountThrottledForAnyProvider(pinnedAccount.Value, quotas, now);
        }

        foreach (AgentProviderId supported in worker.SupportedProviders)
        {
            if (!IsAccountThrottled(supported, pinnedAccount, quotas, now) && !IsProviderCircuitOpen(supported))
            {
                assignedProvider = supported;
                return true;
            }
        }

        return false;
    }

    private bool CanRunProvider(
        AgentProviderId provider,
        AccountId? pinnedAccount,
        WorkerCapabilityAdvertisement worker,
        ConcurrentDictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now) =>
        worker.SupportedProviders.Contains(provider)
        && !IsAccountThrottled(provider, pinnedAccount, quotas, now)
        && !IsProviderCircuitOpen(provider);

    private bool IsProviderCircuitOpen(AgentProviderId provider)
    {
        if (crashLoopBreaker is null)
        {
            return false;
        }

        string key = _providerCircuitKeys.GetOrAdd(provider.Value, static id => string.Concat("provider:", id));
        return crashLoopBreaker.GetState(key) == CircuitState.Open;
    }

    private static bool IsAccountThrottled(
        AgentProviderId provider,
        AccountId? accountId,
        ConcurrentDictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now) =>
        accountId is { } acct
        && quotas.TryGetValue(new ProviderAccountKey(provider.Value, acct.Value), out DateTimeOffset resetUtc)
        && resetUtc > now;

    private static bool IsAccountThrottledForAnyProvider(
        AccountId accountId,
        ConcurrentDictionary<ProviderAccountKey, DateTimeOffset> quotas,
        DateTimeOffset now)
    {
        foreach (KeyValuePair<ProviderAccountKey, DateTimeOffset> entry in quotas)
        {
            if (string.Equals(entry.Key.AccountId, accountId.Value, StringComparison.Ordinal) && entry.Value > now)
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAllOrdinal(IReadOnlyList<string> available, IReadOnlyList<string> required)
    {
        for (int i = 0; i < required.Count; i++)
        {
            string target = required[i];
            bool found = false;
            for (int j = 0; j < available.Count; j++)
            {
                if (string.Equals(available[j], target, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }
}
