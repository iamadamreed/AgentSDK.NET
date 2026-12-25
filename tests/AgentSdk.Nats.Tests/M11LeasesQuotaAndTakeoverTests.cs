using System.Diagnostics;
using System.Text;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Nats.Accounts;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Session.Accounts;
using AgentSdk.WorkQueue;
using Microsoft.Extensions.Time.Testing;
using NATS.Client.Core;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class M11LeasesQuotaAndTakeoverTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task NatsLeaseManager_Acquire_Renew_RevisionChecked_Release_And_TtlClamping()
    {
        await Assert.That(NatsLeaseManager.ClampTtl(TimeSpan.Zero)).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(NatsLeaseManager.ClampTtl(TimeSpan.FromMilliseconds(-500))).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(NatsLeaseManager.ClampTtl(TimeSpan.FromMilliseconds(250))).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(NatsLeaseManager.ClampTtl(TimeSpan.FromMilliseconds(1200))).IsEqualTo(TimeSpan.FromSeconds(2));
        await Assert.That(NatsLeaseManager.FormatTtlHeader(TimeSpan.FromMilliseconds(100))).IsEqualTo("1s");
        await Assert.That(NatsLeaseManager.FormatTtlHeader(TimeSpan.FromMilliseconds(2100))).IsEqualTo("3s");

        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn, static opts => opts.AccountLeaseTtl = TimeSpan.FromSeconds(30));
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            FakeTimeProvider clock = new(BaseTime);
            NatsLeaseManager leases = new(provisioner, subjects, NatsSerializerFactory.CreateDefault(), clock, options);
            string key = NatsLeaseManager.AccountLeaseKey(AgentProviderId.Claude, new AccountId("acct-1"));

            (bool acquired1, NatsAccountLeaseRecord? lease1, ulong rev1) =
                await leases.TryAcquireAsync(key, "worker-a", TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            await Assert.That(acquired1).IsTrue();
            await Assert.That(lease1).IsNotNull();
            await Assert.That(rev1).IsGreaterThan(0UL);
            await Assert.That(lease1!.ExpiresAtUtc).IsEqualTo(BaseTime.AddSeconds(1));

            (bool contended, _, _) = await leases.TryAcquireAsync(key, "worker-b", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await Assert.That(contended).IsFalse();

            (bool badRenew, _) = await leases.TryRenewAsync(key, rev1 + 10, lease1, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await Assert.That(badRenew).IsFalse();

            clock.Advance(TimeSpan.FromSeconds(1));
            (bool renewed, ulong rev2) = await leases.TryRenewAsync(key, rev1, lease1, TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
            await Assert.That(renewed).IsTrue();
            await Assert.That(rev2).IsGreaterThan(rev1);

            (NatsAccountLeaseRecord? persisted, ulong fetchedRev) = await leases.GetLeaseAsync(key).ConfigureAwait(false);
            await Assert.That(persisted).IsNotNull();
            await Assert.That(fetchedRev).IsEqualTo(rev2);
            await Assert.That(persisted!.LeaseToken).IsEqualTo(lease1.LeaseToken);
            await Assert.That(persisted.ExpiresAtUtc).IsEqualTo(BaseTime.AddSeconds(3));

            await Assert.That(await leases.ReleaseAsync(key, rev1).ConfigureAwait(false)).IsFalse();
            await Assert.That(await leases.ReleaseAsync(key, rev2).ConfigureAwait(false)).IsTrue();
            await Assert.That(await leases.ReleaseAsync(key, rev2).ConfigureAwait(false)).IsFalse();

            (bool reacquired, _, _) = await leases.TryAcquireAsync(key, "worker-b", TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await Assert.That(reacquired).IsTrue();
        }
    }

    [Test]
    public async Task NatsLeaseManager_AntigravityExecutionMutex_Serializes_By_Scope()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner provisioner) =
                NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsLeaseManager leases = new(provisioner, subjects, NatsSerializerFactory.CreateDefault(), TimeProvider.System, options);
            await Assert.That(NatsLeaseManager.AntigravityExecutionMutexKey("workspace:alpha"))
                .IsEqualTo("oauth.exec.antigravity.workspace_alpha");

            (bool a1, NatsAccountLeaseRecord? l1, ulong r1) =
                await leases.TryAcquireAntigravityExecutionMutexAsync("scope-a", "w1", TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            (bool a2, _, _) =
                await leases.TryAcquireAntigravityExecutionMutexAsync("scope-a", "w2", TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            (bool b1, _, ulong rb1) =
                await leases.TryAcquireAntigravityExecutionMutexAsync("scope-b", "w2", TimeSpan.FromSeconds(10)).ConfigureAwait(false);

            await Assert.That(a1).IsTrue();
            await Assert.That(a2).IsFalse();
            await Assert.That(b1).IsTrue();

            (bool renewed, ulong r2) =
                await leases.TryRenewAntigravityExecutionMutexAsync("scope-a", r1, l1!, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            await Assert.That(renewed).IsTrue();
            await Assert.That(r2).IsGreaterThan(r1);

            await Assert.That(await leases.ReleaseAntigravityExecutionMutexAsync("scope-a", r2, purge: true).ConfigureAwait(false)).IsTrue();
            await Assert.That(await leases.ReleaseAntigravityExecutionMutexAsync("scope-b", rb1, purge: false).ConfigureAwait(false)).IsTrue();

            (bool a3, _, _) =
                await leases.TryAcquireAntigravityExecutionMutexAsync("scope-a", "w2", TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await Assert.That(a3).IsTrue();
        }
    }

    [Test]
    public async Task NatsAccountQuotaSync_Is_Monotonic_And_Suppresses_SelfEcho_Backoff()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn1 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn1.ConfigureAwait(false))
        {
            NatsConnection conn2 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
            await using (conn2.ConfigureAwait(false))
            {
                await RunQuotaSyncScenarioAsync(conn1, conn2).ConfigureAwait(false);
            }
        }
    }

    [Test]
    public async Task NatsOAuthRefreshCoordinator_Adopts_Rotated_Credentials_And_Latches_OutcomeUnknown()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn1 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn1.ConfigureAwait(false))
        {
            NatsConnection conn2 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
            await using (conn2.ConfigureAwait(false))
            {
                await RunOAuthCoordinationScenarioAsync(conn1, conn2).ConfigureAwait(false);
            }
        }
    }

    [Test]
    public async Task NatsWorkerRegistry_Detects_Dead_Worker_And_Takeover_Fences_Zombie_Writes()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn1 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn1.ConfigureAwait(false))
        {
            NatsConnection conn2 = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
            await using (conn2.ConfigureAwait(false))
            {
                await RunWorkerTakeoverScenarioAsync(conn1, conn2).ConfigureAwait(false);
            }
        }
    }

    private static async Task RunQuotaSyncScenarioAsync(NatsConnection conn1, NatsConnection conn2)
    {
        (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner prov1) =
            NatsBrokerFixture.CreateIsolatedFabric(conn1);
        await prov1.ProvisionAsync().ConfigureAwait(false);
        NatsFabricProvisioner prov2 = new(conn2, options, subjects);

        FakeTimeProvider clock = new(BaseTime);
        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        InMemoryAccountPool pool1 = new(timeProvider: clock);
        InMemoryAccountPool pool2 = new(timeProvider: clock);
        AgentProviderId provider = AgentProviderId.Claude;
        AccountId account = new("acct-quota");
        pool1.RegisterAccount(provider, account);
        pool2.RegisterAccount(provider, account);

        NatsAccountQuotaSync sync1 = new(prov1, subjects, pool1, serializer, clock);
        NatsAccountQuotaSync sync2 = new(prov2, subjects, pool2, serializer, clock);
        await using (sync1.ConfigureAwait(false))
        await using (sync2.ConfigureAwait(false))
        {
            await sync1.StartWatchingAsync().ConfigureAwait(false);
            await sync2.StartWatchingAsync().ConfigureAwait(false);

            DateTimeOffset reset1 = BaseTime.AddMinutes(5);
            (bool updated1, ulong rev1) =
                await sync1.TryPublishQuotaCooldownAsync(provider, account, reset1, applyLocally: true).ConfigureAwait(false);
            await Assert.That(updated1).IsTrue();
            await Assert.That(rev1).IsGreaterThan(0UL);

            await WaitUntilAsync(() => GetCooldown(pool2, provider, account)?.BlockedUntilUtc == reset1, TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMilliseconds(150)).ConfigureAwait(false);

            await Assert.That(GetCooldown(pool1, provider, account)?.BackoffLevel).IsEqualTo(1);
            await Assert.That(GetCooldown(pool2, provider, account)?.BlockedUntilUtc).IsEqualTo(reset1);
            await Assert.That(GetCooldown(pool2, provider, account)?.BackoffLevel).IsEqualTo(1);

            DateTimeOffset olderReset = BaseTime.AddMinutes(2);
            (bool rejectedOlder, ulong observedRev) =
                await sync2.TryPublishQuotaCooldownAsync(provider, account, olderReset).ConfigureAwait(false);
            await Assert.That(rejectedOlder).IsFalse();
            await Assert.That(observedRev).IsEqualTo(rev1);

            DateTimeOffset reset2 = BaseTime.AddMinutes(10);
            (bool updated2, ulong rev2) =
                await sync2.TryPublishQuotaCooldownAsync(provider, account, reset2, applyLocally: true).ConfigureAwait(false);
            await Assert.That(updated2).IsTrue();
            await Assert.That(rev2).IsGreaterThan(rev1);

            await WaitUntilAsync(() => GetCooldown(pool1, provider, account)?.BlockedUntilUtc == reset2, TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            await Assert.That(GetCooldown(pool1, provider, account)?.BackoffLevel).IsEqualTo(2);
            await Assert.That(GetCooldown(pool2, provider, account)?.BackoffLevel).IsEqualTo(2);
        }
    }

    private static async Task RunOAuthCoordinationScenarioAsync(NatsConnection conn1, NatsConnection conn2)
    {
        (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner prov1) =
            NatsBrokerFixture.CreateIsolatedFabric(conn1);
        await prov1.ProvisionAsync().ConfigureAwait(false);
        NatsFabricProvisioner prov2 = new(conn2, options, subjects);

        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        FakeTimeProvider clock = new(BaseTime);
        AgentProviderId provider = AgentProviderId.Claude;
        AccountId account = new("acct-oauth");

        FakeCredentialStore credStore = new(CreateMaterial(provider, account, "v1", "old_" + "tok"));
        NatsLeaseManager leases1 = new(prov1, subjects, serializer, clock, options);
        NatsLeaseManager leases2 = new(prov2, subjects, serializer, clock, options);
        NatsOAuthRefreshCoordinator coord1 = new(
            credStore, leases1, prov1, subjects, serializer, "w1", TimeProvider.System,
            lockTtl: TimeSpan.FromSeconds(10), lockWaitTimeout: TimeSpan.FromSeconds(5), pollInterval: TimeSpan.FromMilliseconds(20));
        NatsOAuthRefreshCoordinator coord2 = new(
            credStore, leases2, prov2, subjects, serializer, "w2", TimeProvider.System,
            lockTtl: TimeSpan.FromSeconds(10), lockWaitTimeout: TimeSpan.FromSeconds(5), pollInterval: TimeSpan.FromMilliseconds(20));

        await VerifyAdoptedOnContentionAsync(credStore, coord1, coord2, provider, account).ConfigureAwait(false);
        await VerifyOutcomeUnknownLatchPersistsAsync(coord1, coord2, provider, account).ConfigureAwait(false);
    }

    private static async Task VerifyAdoptedOnContentionAsync(
        FakeCredentialStore credStore,
        NatsOAuthRefreshCoordinator coord1,
        NatsOAuthRefreshCoordinator coord2,
        AgentProviderId provider,
        AccountId account)
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int refreshCalls = 0;

        Task<OAuthRefreshResult> first = coord1.RefreshSingleFlightAsync(provider, account, async (_, ct) =>
        {
            Interlocked.Increment(ref refreshCalls);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct).ConfigureAwait(false);
            return new OAuthRefreshResult(OAuthRefreshStatus.Refreshed, CreateMaterial(provider, account, "v2", "new_" + "tok"));
        });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        int resolvesBeforeSecond = credStore.ResolveCount;

        Task<OAuthRefreshResult> second = coord2.RefreshSingleFlightAsync(provider, account, (_, _) =>
        {
            Interlocked.Increment(ref refreshCalls);
            return Task.FromResult(new OAuthRefreshResult(OAuthRefreshStatus.Refreshed, CreateMaterial(provider, account, "v3", "dup_" + "tok")));
        });

        await WaitUntilAsync(() => credStore.ResolveCount > resolvesBeforeSecond, TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        release.TrySetResult();

        OAuthRefreshResult r1 = await first.ConfigureAwait(false);
        OAuthRefreshResult r2 = await second.ConfigureAwait(false);

        await Assert.That(r1.Status).IsEqualTo(OAuthRefreshStatus.Refreshed);
        await Assert.That(r2.Status).IsEqualTo(OAuthRefreshStatus.AdoptedExisting);
        await Assert.That(r2.Material?.VersionTag).IsEqualTo("v2");
        await Assert.That(Volatile.Read(ref refreshCalls)).IsEqualTo(1);
    }

    private static async Task VerifyOutcomeUnknownLatchPersistsAsync(
        NatsOAuthRefreshCoordinator coord1,
        NatsOAuthRefreshCoordinator coord2,
        AgentProviderId provider,
        AccountId account)
    {
        int postLatchCalls = 0;
        OAuthRefreshResult unknown = await coord1.RefreshSingleFlightAsync(
            provider,
            account,
            static (_, _) => Task.FromResult(new OAuthRefreshResult(OAuthRefreshStatus.OutcomeUnknown, null, "socket dropped post-wire")))
            .ConfigureAwait(false);
        await Assert.That(unknown.Status).IsEqualTo(OAuthRefreshStatus.OutcomeUnknown);

        OAuthRefreshResult blocked = await coord2.RefreshSingleFlightAsync(provider, account, (_, _) =>
        {
            Interlocked.Increment(ref postLatchCalls);
            return Task.FromResult(new OAuthRefreshResult(OAuthRefreshStatus.Refreshed, CreateMaterial(provider, account, "v4", "should_" + "not")));
        }).ConfigureAwait(false);
        await Assert.That(blocked.Status).IsEqualTo(OAuthRefreshStatus.OutcomeUnknown);
        await Assert.That(Volatile.Read(ref postLatchCalls)).IsEqualTo(0);

        await coord2.ResetUnknownOutcomeAsync(provider, account).ConfigureAwait(false);
        OAuthRefreshResult recovered = await coord1.RefreshSingleFlightAsync(provider, account, (_, _) =>
        {
            Interlocked.Increment(ref postLatchCalls);
            return Task.FromResult(new OAuthRefreshResult(OAuthRefreshStatus.Refreshed, CreateMaterial(provider, account, "v5", "fresh_" + "tok")));
        }).ConfigureAwait(false);
        await Assert.That(recovered.Status).IsEqualTo(OAuthRefreshStatus.Refreshed);
        await Assert.That(recovered.Material?.VersionTag).IsEqualTo("v5");
        await Assert.That(Volatile.Read(ref postLatchCalls)).IsEqualTo(1);
    }

    private static async Task RunWorkerTakeoverScenarioAsync(NatsConnection conn1, NatsConnection conn2)
    {
        (NatsFabricOptions options, SubjectRegistry subjects, NatsFabricProvisioner prov1) =
            NatsBrokerFixture.CreateIsolatedFabric(conn1);
        await prov1.ProvisionAsync().ConfigureAwait(false);
        NatsFabricProvisioner prov2 = new(conn2, options, subjects);

        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        FakeTimeProvider clock = new(BaseTime);
        NatsSessionRegistry sessions = new(conn2, prov2, subjects, serializer);
        NatsWorkerRegistry worker1 = new(conn1, prov1, subjects, serializer, clock);
        NatsWorkerRegistry watcher = new(conn2, prov2, subjects, serializer, clock);
        await using (worker1.ConfigureAwait(false))
        await using (watcher.ConfigureAwait(false))
        {
            WorkerId deadId = new("worker-dead");
            WorkerId liveId = new("worker-live");
            SessionId orphanSessionId = new($"orphan-{Guid.NewGuid():N}"[..14]);
            SessionId healthySessionId = new($"healthy-{Guid.NewGuid():N}"[..14]);

            SessionSnapshot orphanSnap = CreateSnapshot(orphanSessionId, workerEpoch: 1);
            SessionSnapshot healthySnap = CreateSnapshot(healthySessionId, workerEpoch: 1);
            await sessions.SaveAsync(orphanSnap).ConfigureAwait(false);
            await sessions.SaveAsync(healthySnap).ConfigureAwait(false);

            await worker1.UpsertHeartbeatAsync(CreateAdvertisement(deadId, BaseTime.AddMinutes(5))).ConfigureAwait(false);
            await worker1.UpsertHeartbeatAsync(CreateAdvertisement(liveId, BaseTime.AddMinutes(5))).ConfigureAwait(false);

            TaskCompletionSource<WorkerId> lostTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await watcher.StartWatchingAsync(
                (lostId, _) =>
                {
                    if (lostId == deadId)
                    {
                        lostTcs.TrySetResult(lostId);
                    }

                    return Task.CompletedTask;
                },
                sweepInterval: TimeSpan.Zero).ConfigureAwait(false);

            await Assert.That(await watcher.IsWorkerLiveAsync(liveId).ConfigureAwait(false)).IsTrue();
            await VerifyLiveNotFencedAndTakeoverAsync(worker1, watcher, sessions, deadId, liveId, orphanSnap, healthySessionId, lostTcs)
                .ConfigureAwait(false);
        }
    }

    private static async Task VerifyLiveNotFencedAndTakeoverAsync(
        NatsWorkerRegistry worker1,
        NatsWorkerRegistry watcher,
        NatsSessionRegistry sessions,
        WorkerId deadId,
        WorkerId liveId,
        SessionSnapshot orphanSnap,
        SessionId healthySessionId,
        TaskCompletionSource<WorkerId> lostTcs)
    {
        IReadOnlyList<SessionSnapshot> noFence =
            await watcher.TakeoverOrphanedSessionsAsync(liveId, [healthySessionId], sessions).ConfigureAwait(false);
        await Assert.That(noFence.Count).IsEqualTo(0);
        await Assert.That((await sessions.GetAsync(healthySessionId).ConfigureAwait(false))?.WorkerEpoch).IsEqualTo(1UL);

        await worker1.RemoveWorkerAsync(deadId).ConfigureAwait(false);
        WorkerId lostWorker = await lostTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.That(lostWorker).IsEqualTo(deadId);

        IReadOnlyList<SessionSnapshot> takenOver =
            await watcher.TakeoverOrphanedSessionsAsync(deadId, [orphanSnap.SessionId], sessions).ConfigureAwait(false);
        await Assert.That(takenOver.Count).IsEqualTo(1);
        await Assert.That(takenOver[0].WorkerEpoch).IsEqualTo(2UL);

        await Assert.That(async () => await sessions.SaveAsync(orphanSnap with { CompletedTurns = 99 }).ConfigureAwait(false))
            .Throws<SessionConflictException>();

        await Assert.That((await sessions.GetAsync(healthySessionId).ConfigureAwait(false))?.WorkerEpoch).IsEqualTo(1UL);
    }

    private static AccountCooldownState? GetCooldown(InMemoryAccountPool pool, AgentProviderId provider, AccountId account)
    {
        IReadOnlyList<AccountPoolEntry> snapshot = pool.GetSnapshot(provider);
        foreach (AccountPoolEntry entry in snapshot)
        {
            if (entry.AccountId == account)
            {
                return entry.Cooldown;
            }
        }

        return null;
    }

    private static AccountAuthMaterial CreateMaterial(AgentProviderId provider, AccountId account, string versionTag, string secret) =>
        new()
        {
            Provider = provider,
            AccountId = account,
            Kind = AccountAuthKind.StaticOAuthToken,
            SecretBytes = Encoding.UTF8.GetBytes(secret),
            VersionTag = versionTag,
        };

    private static WorkerCapabilityAdvertisement CreateAdvertisement(WorkerId workerId, DateTimeOffset expiresAtUtc) =>
        new()
        {
            WorkerId = workerId,
            SupportedProviders = [AgentProviderId.Claude],
            HeartbeatExpiresAtUtc = expiresAtUtc,
        };

    private static SessionSnapshot CreateSnapshot(SessionId sid, ulong workerEpoch) =>
        new()
        {
            SessionId = sid,
            Provider = AgentProviderId.Claude,
            State = SessionState.WarmIdle,
            WorkerEpoch = workerEpoch,
            UpdatedAtUtc = BaseTime,
        };

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(startTimestamp) < timeout)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25)).ConfigureAwait(false);
        }
    }

    private sealed class FakeCredentialStore(AccountAuthMaterial initial) : IAccountCredentialStore
    {
        private readonly Lock _gate = new();
        private AccountAuthMaterial _current = initial;
        private int _resolveCount;

        public int ResolveCount => Volatile.Read(ref _resolveCount);

        public ValueTask<AccountAuthMaterial?> ResolveAsync(
            AgentProviderId provider,
            AccountId accountId,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _resolveCount);
            lock (_gate)
            {
                return ValueTask.FromResult<AccountAuthMaterial?>(_current);
            }
        }

        public ValueTask<IReadOnlyList<AccountId>> ListAccountsAsync(
            AgentProviderId provider,
            CancellationToken ct = default)
        {
            lock (_gate)
            {
                return ValueTask.FromResult<IReadOnlyList<AccountId>>([_current.AccountId]);
            }
        }

        public ValueTask<bool> TryCommitRefreshedAsync(
            AccountAuthMaterial updated,
            string? expectedVersionTag,
            CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (!string.Equals(_current.VersionTag, expectedVersionTag, StringComparison.Ordinal))
                {
                    return ValueTask.FromResult(false);
                }

                _current = updated;
                return ValueTask.FromResult(true);
            }
        }
    }
}
