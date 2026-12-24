using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Accounts;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Session.Accounts;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Runtime;
using AgentSdk.Session.Storage;
using AgentSdk.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class AccountPoolAndFailoverTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 24, 5, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Pool_Soft_Utilization_Filters_FiveHour_And_SevenDay_And_Treats_Expired_Window_As_Zero()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryAccountPool pool = new(new AccountPoolOptions { SoftUtilizationThreshold = 0.80 }, time);
        AgentProviderId provider = NewUniqueProvider("soft");
        AccountId account5h = new("acct-5h");
        AccountId account7d = new("acct-7d");
        pool.RegisterAccount(provider, account5h);
        pool.RegisterAccount(provider, account7d);

        DateTimeOffset reset5h = BaseTime.AddMinutes(30);
        DateTimeOffset reset7d = BaseTime.AddHours(12);
        pool.RecordQuotaObservation(CreateQuota(provider, account5h, "allowed", "5h", 0.85, reset5h));
        pool.RecordQuotaObservation(CreateQuota(provider, account7d, "allowed", "7d", 0.90, reset7d));

        bool acquired = pool.TryAcquire(provider, preferredAccountId: null, excludedAccounts: null, out AccountLease? lease, out DateTimeOffset? retryAt);
        await Assert.That(acquired).IsFalse();
        await Assert.That(lease).IsNull();
        await Assert.That(retryAt).IsEqualTo(reset5h);

        time.Advance(TimeSpan.FromMinutes(30));

        bool afterReset5h = pool.TryAcquire(provider, preferredAccountId: null, excludedAccounts: null, out AccountLease? lease5h, out _);
        await Assert.That(afterReset5h).IsTrue();
        await Assert.That(lease5h!.AccountId).IsEqualTo(account5h);
        pool.Release(lease5h);

        time.Advance(TimeSpan.FromHours(12));

        bool afterReset7d = pool.TryAcquire(provider, account7d, excludedAccounts: null, out AccountLease? lease7d, out _);
        await Assert.That(afterReset7d).IsTrue();
        await Assert.That(lease7d!.AccountId).IsEqualTo(account7d);
    }

    [Test]
    public async Task Pool_Prefers_Lower_FiveHour_Utilization_Among_Eligible_Accounts()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryAccountPool pool = new(new AccountPoolOptions { SoftUtilizationThreshold = 0.80 }, time);
        AgentProviderId provider = NewUniqueProvider("util");
        AccountId busy = new("acct-a");
        AccountId light = new("acct-b");
        pool.RegisterAccount(provider, busy);
        pool.RegisterAccount(provider, light);

        pool.RecordQuotaObservation(CreateQuota(provider, busy, "allowed", "5h", 0.65, BaseTime.AddHours(1)));
        pool.RecordQuotaObservation(CreateQuota(provider, light, "allowed", "5h", 0.15, BaseTime.AddHours(1)));

        bool acquired = pool.TryAcquire(provider, preferredAccountId: null, excludedAccounts: null, out AccountLease? lease, out _);
        await Assert.That(acquired).IsTrue();
        await Assert.That(lease!.AccountId).IsEqualTo(light);
    }

    [Test]
    public async Task Pool_Absolute_Utc_Cooldown_Expires_At_Exact_Timestamp()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryAccountPool pool = new(timeProvider: time);
        AgentProviderId provider = NewUniqueProvider("cool");
        AccountId account = new("acct-a");
        pool.RegisterAccount(provider, account);

        DateTimeOffset blockedUntil = BaseTime.AddMinutes(5);
        pool.MarkCooldown(provider, account, blockedUntil, "rate_limit");

        bool whileCooling = pool.TryAcquire(provider, preferredAccountId: null, excludedAccounts: null, out _, out DateTimeOffset? retryAt);
        await Assert.That(whileCooling).IsFalse();
        await Assert.That(retryAt).IsEqualTo(blockedUntil);

        time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        bool oneSecondEarly = pool.TryAcquire(provider, preferredAccountId: null, excludedAccounts: null, out _, out _);
        await Assert.That(oneSecondEarly).IsFalse();

        time.Advance(TimeSpan.FromSeconds(1));
        bool atExpiry = pool.TryAcquire(provider, preferredAccountId: null, excludedAccounts: null, out AccountLease? lease, out _);
        await Assert.That(atExpiry).IsTrue();
        await Assert.That(lease!.AccountId).IsEqualTo(account);
        await Assert.That(pool.GetSnapshot(provider)[0].Status).IsEqualTo(AccountStatus.Ready);
    }

    [Test]
    public async Task Pool_Identity_Cursor_RoundRobin_Remains_Consistent_When_Account_Cools_And_Returns()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryAccountPool pool = new(timeProvider: time);
        AgentProviderId provider = NewUniqueProvider("rr");
        AccountId a = new("a");
        AccountId b = new("b");
        AccountId c = new("c");
        pool.RegisterAccount(provider, a);
        pool.RegisterAccount(provider, b);
        pool.RegisterAccount(provider, c);

        AccountLease first = MustAcquire(pool, provider);
        await Assert.That(first.AccountId).IsEqualTo(a);
        pool.Release(first);

        pool.MarkCooldown(provider, b, BaseTime.AddMinutes(5), "temporary");

        AccountLease second = MustAcquire(pool, provider);
        await Assert.That(second.AccountId).IsEqualTo(c);
        pool.Release(second);

        time.Advance(TimeSpan.FromMinutes(5));

        AccountLease third = MustAcquire(pool, provider);
        pool.Release(third);
        AccountLease fourth = MustAcquire(pool, provider);
        pool.Release(fourth);
        AccountLease fifth = MustAcquire(pool, provider);
        pool.Release(fifth);

        await Assert.That(third.AccountId).IsEqualTo(a);
        await Assert.That(fourth.AccountId).IsEqualTo(b);
        await Assert.That(fifth.AccountId).IsEqualTo(c);
    }

    [Test]
    public async Task Pool_InFlight_Launch_Reservations_Spread_Bursts_And_Prune_After_Timeout()
    {
        FakeTimeProvider time = new(BaseTime);
        TimeSpan reservationTimeout = TimeSpan.FromSeconds(30);
        InMemoryAccountPool pool = new(new AccountPoolOptions
        {
            MaxConcurrentSessionsPerAccount = 1,
            InFlightLaunchReservationTimeout = reservationTimeout,
        }, time);
        AgentProviderId provider = NewUniqueProvider("burst");
        AccountId a = new("acct-a");
        AccountId b = new("acct-b");
        pool.RegisterAccount(provider, a);
        pool.RegisterAccount(provider, b);

        AccountLease lease1 = MustAcquire(pool, provider);
        AccountLease lease2 = MustAcquire(pool, provider);
        await Assert.That(lease1.AccountId).IsEqualTo(a);
        await Assert.That(lease2.AccountId).IsEqualTo(b);

        bool third = pool.TryAcquire(provider, preferredAccountId: null, excludedAccounts: null, out _, out _);
        await Assert.That(third).IsFalse();

        IReadOnlyList<AccountPoolEntry> beforeExpiry = pool.GetSnapshot(provider);
        await Assert.That(beforeExpiry[0].InFlightLaunches).IsEqualTo(1);
        await Assert.That(beforeExpiry[1].InFlightLaunches).IsEqualTo(1);

        time.Advance(reservationTimeout);

        IReadOnlyList<AccountPoolEntry> afterExpiry = pool.GetSnapshot(provider);
        await Assert.That(afterExpiry[0].InFlightLaunches).IsEqualTo(0);
        await Assert.That(afterExpiry[1].InFlightLaunches).IsEqualTo(0);
        await Assert.That(MustAcquire(pool, provider).AccountId).IsEqualTo(a);
    }

    [Test]
    public async Task Pool_MaxConcurrentSessionsPerAccount_Counts_Active_And_InFlight_And_Release_Is_Idempotent()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryAccountPool pool = new(new AccountPoolOptions { MaxConcurrentSessionsPerAccount = 2 }, time);
        AgentProviderId provider = NewUniqueProvider("cap");
        AccountId a = new("acct-a");
        pool.RegisterAccount(provider, a);

        AccountLease lease1 = MustAcquire(pool, provider);
        pool.ConfirmLaunchStarted(lease1);
        pool.ConfirmLaunchStarted(lease1);
        AccountLease lease2 = MustAcquire(pool, provider);

        bool overCap = pool.TryAcquire(provider, preferredAccountId: null, excludedAccounts: null, out _, out _);
        await Assert.That(overCap).IsFalse();

        AccountPoolEntry mid = pool.GetSnapshot(provider)[0];
        await Assert.That(mid.ActiveSessions).IsEqualTo(1);
        await Assert.That(mid.InFlightLaunches).IsEqualTo(1);

        pool.Release(lease1);
        pool.Release(lease1);
        AccountPoolEntry afterFirstRelease = pool.GetSnapshot(provider)[0];
        await Assert.That(afterFirstRelease.ActiveSessions).IsEqualTo(0);
        await Assert.That(afterFirstRelease.InFlightLaunches).IsEqualTo(1);

        AccountLease lease3 = MustAcquire(pool, provider);
        await Assert.That(lease3.AccountId).IsEqualTo(a);

        pool.Release(lease2);
        pool.Release(lease3);
        AccountPoolEntry afterAll = pool.GetSnapshot(provider)[0];
        await Assert.That(afterAll.ActiveSessions).IsEqualTo(0);
        await Assert.That(afterAll.InFlightLaunches).IsEqualTo(0);
    }

    [Test]
    public async Task Pool_SetAccountStatus_Excludes_Paused_SignedOut_And_Unhealthy_Accounts()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryAccountPool pool = new(timeProvider: time);
        AgentProviderId provider = NewUniqueProvider("status");
        AccountId a = new("acct-a");
        pool.RegisterAccount(provider, a);

        AccountStatus[] blocked = [AccountStatus.Paused, AccountStatus.SignedOut, AccountStatus.Unhealthy];
        foreach (AccountStatus status in blocked)
        {
            pool.SetAccountStatus(provider, a, status);
            bool acquired = pool.TryAcquire(provider, preferredAccountId: null, excludedAccounts: null, out _, out _);
            await Assert.That(acquired).IsFalse();
        }

        pool.SetAccountStatus(provider, a, AccountStatus.Ready);
        AccountLease lease = MustAcquire(pool, provider);
        await Assert.That(lease.AccountId).IsEqualTo(a);
    }

    [Test]
    public async Task Pool_RecordQuotaObservation_Updates_Matching_Window_Preserves_Other_And_Cools_On_Rejected()
    {
        FakeTimeProvider time = new(BaseTime);
        TimeSpan defaultCooldown = TimeSpan.FromMinutes(7);
        InMemoryAccountPool pool = new(new AccountPoolOptions { DefaultCooldownDuration = defaultCooldown }, time);
        AgentProviderId provider = NewUniqueProvider("obs");
        AccountId a = new("acct-a");
        pool.RegisterAccount(provider, a);

        DateTimeOffset reset5h = BaseTime.AddHours(2);
        DateTimeOffset reset7d = BaseTime.AddDays(3);
        pool.RecordQuotaObservation(CreateQuota(provider, a, "allowed", "5h", 0.35, reset5h));
        pool.RecordQuotaObservation(CreateQuota(provider, a, "warning", "weekly", 0.62, reset7d));

        AccountQuotaSnapshot? snap1 = pool.GetSnapshot(provider)[0].Quota;
        await Assert.That(snap1!.FiveHourUtilization).IsEqualTo(0.35);
        await Assert.That(snap1.FiveHourResetsAtUtc).IsEqualTo(reset5h);
        await Assert.That(snap1.SevenDayUtilization).IsEqualTo(0.62);
        await Assert.That(snap1.SevenDayResetsAtUtc).IsEqualTo(reset7d);
        await Assert.That(snap1.Status).IsEqualTo("warning");

        pool.RecordQuotaObservation(CreateQuota(provider, a, "rejected", "5h", 1.0, resetsAtUtc: null));

        AccountPoolEntry afterReject = pool.GetSnapshot(provider)[0];
        await Assert.That(afterReject.Status).IsEqualTo(AccountStatus.CoolingDown);
        await Assert.That(afterReject.Cooldown!.BlockedUntilUtc).IsEqualTo(BaseTime + defaultCooldown);
        await Assert.That(afterReject.Quota!.SevenDayUtilization).IsEqualTo(0.62);
        await Assert.That(afterReject.Quota.SevenDayResetsAtUtc).IsEqualTo(reset7d);
    }

    [Test]
    public async Task Pool_Selection_Metrics_Emit_Bounded_Tags_And_Never_Include_AccountId_Or_Email()
    {
        FakeTimeProvider time = new(BaseTime);
        InMemoryAccountPool pool = new(timeProvider: time);
        AgentProviderId provider = NewUniqueProvider("otel");
        AccountId syntheticAccount = new("acct-alpha-slot");
        pool.RegisterAccount(provider, syntheticAccount);

        ConcurrentQueue<MetricSample> samples = new();
        using MeterListener listener = CreatePoolMeterListener(provider.Value, samples);

        AccountLease selected = MustAcquire(pool, provider);
        pool.Release(selected);

        AccountLease sticky = MustAcquire(pool, provider, preferred: syntheticAccount);
        pool.Release(sticky);

        pool.MarkCooldown(provider, syntheticAccount, BaseTime.AddMinutes(5));
        bool exhausted = pool.TryAcquire(provider, preferredAccountId: null, excludedAccounts: null, out _, out _);
        await Assert.That(exhausted).IsFalse();

        MetricSample[] recorded = [.. samples];
        await Assert.That(recorded.Length).IsEqualTo(3);

        string[] outcomes = [.. recorded.Select(s => s.Tags[AgentSdkDiagnostics.AccountPoolOutcomeTag] ?? string.Empty)];
        await Assert.That(outcomes).Contains("selected");
        await Assert.That(outcomes).Contains("sticky");
        await Assert.That(outcomes).Contains("exhausted");

        await AssertNoPiiTagsAsync(recorded, syntheticAccount.Value).ConfigureAwait(false);
    }

    [Test]
    public async Task Runtime_Acquires_Account_And_Resolves_AuthMaterial_Into_HarnessStartSpec()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            AgentProviderId provider = NewUniqueProvider("auth");
            AccountId accountId = new("acct-primary");
            byte[] syntheticSecret = Encoding.UTF8.GetBytes($"synthetic-cred-{Guid.NewGuid():N}");

            InMemoryAccountPool pool = new(timeProvider: time);
            pool.RegisterAccount(provider, accountId);

            InMemoryAccountCredentialStore store = new();
            store.Set(new AccountAuthMaterial
            {
                Provider = provider,
                AccountId = accountId,
                Kind = AccountAuthKind.StaticOAuthToken,
                SecretBytes = syntheticSecret,
            });

            InMemoryHarnessDriver driver = CreateEchoDriver(provider, "hello-auth");
            FakeProcessHost host = CreateEchoProcessHost(time);
            SessionRuntime runtime = CreateRuntime(tempRoot, provider, "sess-auth", driver, host, time, pool, store);
            await using (runtime.ConfigureAwait(false))
            {
                TurnResult result = await runtime.SendAsync("ping").ConfigureAwait(false);
                await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(driver.PlannedSpecs.Count).IsEqualTo(1);
                await Assert.That(driver.PlannedSpecs[0].AccountId).IsEqualTo(accountId);
                await Assert.That(driver.PlannedSpecs[0].AccountAuth).IsNotNull();
                await Assert.That(driver.PlannedSpecs[0].AccountAuth!.AccountId).IsEqualTo(accountId);
                await Assert.That(driver.PlannedSpecs[0].AccountAuth!.SecretBytes.ToArray().SequenceEqual(syntheticSecret)).IsTrue();
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task Runtime_Preserves_Sticky_Account_Across_Sleep_Resume_And_Fork()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            AgentProviderId provider = NewUniqueProvider("sticky");
            AccountId a = new("acct-a");
            AccountId b = new("acct-b");

            InMemoryAccountPool pool = new(timeProvider: time);
            pool.RegisterAccount(provider, a);
            pool.RegisterAccount(provider, b);

            InMemoryHarnessDriver driver = CreateEchoDriver(provider, "ok");
            FakeProcessHost host = CreateEchoProcessHost(time);
            SessionRuntime runtime = CreateRuntime(
                tempRoot,
                provider,
                "sess-sticky",
                driver,
                host,
                time,
                pool,
                credentialStore: null);
            await using (runtime.ConfigureAwait(false))
            {
                await Assert.That((await runtime.SendAsync("turn-1").ConfigureAwait(false)).Outcome).IsEqualTo(TurnOutcome.Success);
                await runtime.SleepAsync().ConfigureAwait(false);
                await Assert.That((await runtime.SendAsync("turn-2").ConfigureAwait(false)).Outcome).IsEqualTo(TurnOutcome.Success);

                await Assert.That(driver.PlannedSpecs.Count).IsEqualTo(2);
                await Assert.That(driver.PlannedSpecs[0].AccountId).IsEqualTo(a);
                await Assert.That(driver.PlannedSpecs[1].Mode).IsEqualTo(StartMode.Resume);
                await Assert.That(driver.PlannedSpecs[1].AccountId).IsEqualTo(a);

                IAgentSession child = await runtime.ForkAsync().ConfigureAwait(false);
                await using (child.ConfigureAwait(false))
                {
                    await Assert.That(child.CurrentSnapshot.AccountId).IsEqualTo(a);
                    await Assert.That((await child.SendAsync("child-1").ConfigureAwait(false)).Outcome).IsEqualTo(TurnOutcome.Success);
                    await Assert.That(driver.PlannedSpecs[2].AccountId).IsEqualTo(a);
                }
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task Runtime_Stamps_Passive_Quota_Events_With_Trusted_AccountId()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            AgentProviderId provider = NewUniqueProvider("trust");
            AccountId trusted = new("acct-trusted");
            AccountId bogus = new("acct-bogus");

            InMemoryAccountPool pool = new(timeProvider: time);
            pool.RegisterAccount(provider, trusted);

            InMemoryHarnessDriver driver = CreateQuotaDriver(
                provider,
                (_, lineNo, ts) =>
                [
                    CreateQuota(provider, bogus, "allowed", "5h", 0.25, ts.AddHours(1), $"q-a-{lineNo}"),
                    CreateQuota(provider, bogus, "warning", "7d", 0.72, ts.AddDays(2), $"q-w-{lineNo}"),
                    CreateQuota(provider, bogus, "rejected", "5h", 1.0, ts.AddMinutes(10), $"q-r-{lineNo}"),
                ]);
            FakeProcessHost host = CreateEchoProcessHost(time);
            SessionRuntime runtime = CreateRuntime(tempRoot, provider, "sess-trust", driver, host, time, pool, credentialStore: null);
            await using (runtime.ConfigureAwait(false))
            {
                TurnResult result = await runtime.SendAsync("run").ConfigureAwait(false);
                await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.QuotaLimit);

                IReadOnlyList<AccountPoolEntry> snapshot = pool.GetSnapshot(provider);
                await Assert.That(snapshot.Count).IsEqualTo(1);
                await Assert.That(snapshot[0].AccountId).IsEqualTo(trusted);
                await Assert.That(snapshot[0].Status).IsEqualTo(AccountStatus.CoolingDown);
                await Assert.That(snapshot[0].Quota!.SevenDayUtilization).IsEqualTo(0.72);
                await Assert.That(snapshot[0].Quota!.FiveHourUtilization).IsEqualTo(1.0);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task Runtime_PreOutput_Quota_Failover_Switches_To_Healthy_Account_And_Emits_Metric()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            AgentProviderId provider = NewUniqueProvider("failover");
            AccountId a = new("acct-alpha-slot");
            AccountId b = new("acct-beta-slot");

            InMemoryAccountPool pool = new(timeProvider: time);
            pool.RegisterAccount(provider, a);
            pool.RegisterAccount(provider, b);

            ConcurrentQueue<MetricSample> samples = new();
            using MeterListener listener = CreatePoolMeterListener(provider.Value, samples);

            int attempt = 0;
            InMemoryHarnessDriver driver = CreateQuotaDriver(
                provider,
                (sessionId, lineNo, ts) =>
                {
                    int current = Interlocked.Increment(ref attempt);
                    return current == 1
                        ? [CreateQuota(provider, a, "rejected", "5h", 1.0, ts.AddMinutes(15), $"q-{lineNo}", sessionId)]
                        : BuildSuccessTurnEvents(sessionId, lineNo, ts, "recovered");
                });
            FakeProcessHost host = CreateEchoProcessHost(time);
            SessionRuntime runtime = CreateRuntime(
                tempRoot,
                provider,
                "sess-failover",
                driver,
                host,
                time,
                pool,
                credentialStore: null,
                allowPreOutputFailover: true);

            await using (runtime.ConfigureAwait(false))
            {
                TurnResult result = await runtime.SendAsync("hello").ConfigureAwait(false);
                await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(result.ResponseText).IsEqualTo("recovered");
                await Assert.That(driver.PlannedSpecs.Count).IsEqualTo(2);
                await Assert.That(driver.PlannedSpecs[0].AccountId).IsEqualTo(a);
                await Assert.That(driver.PlannedSpecs[1].AccountId).IsEqualTo(b);

                MetricSample[] failovers = [.. samples.Where(s => string.Equals(s.InstrumentName, AgentSdkDiagnostics.AccountFailoversMetricName, StringComparison.Ordinal))];
                await Assert.That(failovers.Length).IsEqualTo(1);
                await Assert.That(failovers[0].Tags[AgentSdkDiagnostics.AccountFailoverReasonTag]).IsEqualTo("pre_output_quota_rejected");
                await AssertNoPiiTagsAsync(failovers, a.Value).ConfigureAwait(false);
                await AssertNoPiiTagsAsync(failovers, b.Value).ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task Runtime_PostOutput_Quota_Rejection_Does_Not_Failover_MidTurn()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            AgentProviderId provider = NewUniqueProvider("postout");
            AccountId a = new("acct-a");
            AccountId b = new("acct-b");

            InMemoryAccountPool pool = new(timeProvider: time);
            pool.RegisterAccount(provider, a);
            pool.RegisterAccount(provider, b);

            ConcurrentQueue<MetricSample> samples = new();
            using MeterListener listener = CreatePoolMeterListener(provider.Value, samples);

            InMemoryHarnessDriver driver = CreateQuotaDriver(
                provider,
                (sessionId, lineNo, ts) =>
                [
                    new TurnEvent { SessionId = sessionId, JournalEpoch = "j1", TurnId = "t1", IsCompleted = false, EventId = $"ts-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
                    new ContentDeltaEvent { SessionId = sessionId, JournalEpoch = "j1", ItemId = $"i-{lineNo}", ByteOffset = 0, DeltaText = "partial-", EventId = $"d-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
                    CreateQuota(provider, a, "rejected", "5h", 1.0, ts.AddMinutes(10), $"q-{lineNo}", sessionId),
                ]);
            FakeProcessHost host = CreateEchoProcessHost(time);
            SessionRuntime runtime = CreateRuntime(
                tempRoot,
                provider,
                "sess-postout",
                driver,
                host,
                time,
                pool,
                credentialStore: null,
                allowPreOutputFailover: true);

            await using (runtime.ConfigureAwait(false))
            {
                TurnResult result = await runtime.SendAsync("hello").ConfigureAwait(false);
                await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.QuotaLimit);
                await Assert.That(driver.PlannedSpecs.Count).IsEqualTo(1);
                await Assert.That(driver.PlannedSpecs[0].AccountId).IsEqualTo(a);

                int failoverCount = samples.Count(s => string.Equals(s.InstrumentName, AgentSdkDiagnostics.AccountFailoversMetricName, StringComparison.Ordinal));
                await Assert.That(failoverCount).IsEqualTo(0);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task Runtime_AllowAccountSwitchOnResume_Switches_Cooling_Sticky_Account_And_Flags_Spec()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            AgentProviderId provider = NewUniqueProvider("resumesw");
            AccountId a = new("acct-a");
            AccountId b = new("acct-b");

            InMemoryAccountPool pool = new(timeProvider: time);
            pool.RegisterAccount(provider, a);
            pool.RegisterAccount(provider, b);

            ConcurrentQueue<MetricSample> samples = new();
            using MeterListener listener = CreatePoolMeterListener(provider.Value, samples);

            InMemoryHarnessDriver driver = CreateEchoDriver(provider, "ok");
            FakeProcessHost host = CreateEchoProcessHost(time);
            SessionRuntime runtime = CreateRuntime(
                tempRoot,
                provider,
                "sess-resumesw",
                driver,
                host,
                time,
                pool,
                credentialStore: null,
                allowSwitchOnResume: true);

            await using (runtime.ConfigureAwait(false))
            {
                await Assert.That((await runtime.SendAsync("turn-1").ConfigureAwait(false)).Outcome).IsEqualTo(TurnOutcome.Success);
                await runtime.SleepAsync().ConfigureAwait(false);

                pool.MarkCooldown(provider, a, BaseTime.AddMinutes(30), "exhausted");

                await Assert.That((await runtime.SendAsync("turn-2").ConfigureAwait(false)).Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(driver.PlannedSpecs.Count).IsEqualTo(2);
                await Assert.That(driver.PlannedSpecs[0].AccountId).IsEqualTo(a);
                await Assert.That(driver.PlannedSpecs[1].Mode).IsEqualTo(StartMode.Resume);
                await Assert.That(driver.PlannedSpecs[1].AccountId).IsEqualTo(b);
                await Assert.That(driver.PlannedSpecs[1].AllowAccountSwitchOnResume).IsTrue();

                MetricSample[] failovers = [.. samples.Where(s => string.Equals(s.InstrumentName, AgentSdkDiagnostics.AccountFailoversMetricName, StringComparison.Ordinal))];
                await Assert.That(failovers.Length).IsEqualTo(1);
                await Assert.That(failovers[0].Tags[AgentSdkDiagnostics.AccountFailoverReasonTag]).IsEqualTo("resume_cooldown");
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task Runtime_And_DirectAgentClient_Throw_QuotaExceededException_When_Pool_Is_Exhausted()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            AgentProviderId provider = AgentProviderId.Claude;
            InMemoryAccountPool pool = new(timeProvider: time);
            InMemoryHarnessDriver driver = CreateEchoDriver(provider, "never");
            FakeProcessHost host = CreateEchoProcessHost(time);

            DirectAgentClient client = new(new DirectAgentClientOptions
            {
                Drivers = [driver],
                ProcessHost = host,
                AccountPool = pool,
                TimeProvider = time,
                SessionStateRootDirectory = tempRoot,
                DefaultWorkingDirectory = tempRoot,
            });
            await using (client.ConfigureAwait(false))
            {
                IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
                {
                    WorkingDirectory = tempRoot,
                    ProviderOverride = provider,
                }).ConfigureAwait(false);

                await Assert.That(async () => await session.SendAsync("ping").ConfigureAwait(false))
                    .Throws<QuotaExceededException>();
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static AgentProviderId NewUniqueProvider(string suffix) =>
        new(string.Concat("test-", suffix, "-", Guid.NewGuid().ToString("N")));

    private static AccountLease MustAcquire(InMemoryAccountPool pool, AgentProviderId provider, AccountId? preferred = null)
    {
        bool ok = pool.TryAcquire(provider, preferred, excludedAccounts: null, out AccountLease? lease, out _);
        if (!ok || lease is null)
        {
            throw new InvalidOperationException($"Expected lease acquisition to succeed for provider '{provider.Value}'.");
        }

        return lease;
    }

    private static QuotaObservedEvent CreateQuota(
        AgentProviderId provider,
        AccountId accountId,
        string status,
        string? window,
        double? utilization,
        DateTimeOffset? resetsAtUtc,
        string eventId = "evt-quota",
        SessionId? sessionId = null) => new()
        {
            SessionId = sessionId ?? new SessionId("sess-quota"),
            JournalEpoch = "j1",
            EventId = eventId,
            Provider = provider,
            AccountId = accountId,
            Status = status,
            LimitingWindow = window,
            Utilization = utilization,
            ResetsAtUtc = resetsAtUtc,
        };

    private static MeterListener CreatePoolMeterListener(string targetProvider, ConcurrentQueue<MetricSample> samples)
    {
        MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(instrument.Name, AgentSdkDiagnostics.AccountPoolSelectionsMetricName, StringComparison.Ordinal)
                || string.Equals(instrument.Name, AgentSdkDiagnostics.AccountFailoversMetricName, StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            Dictionary<string, string?> captured = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                captured[tag.Key] = tag.Value?.ToString();
            }

            if (captured.TryGetValue(AgentSdkDiagnostics.ProviderNameTag, out string? prov)
                && string.Equals(prov, targetProvider, StringComparison.Ordinal))
            {
                samples.Enqueue(new MetricSample(instrument.Name, captured));
            }
        });
        listener.Start();
        return listener;
    }

    private static async Task AssertNoPiiTagsAsync(IReadOnlyList<MetricSample> samples, string accountIdValue)
    {
        foreach (MetricSample sample in samples)
        {
            foreach (KeyValuePair<string, string?> kvp in sample.Tags)
            {
                await Assert.That(kvp.Key.Contains("account.id", StringComparison.OrdinalIgnoreCase)).IsFalse();
                await Assert.That(kvp.Key.Contains("account_id", StringComparison.OrdinalIgnoreCase)).IsFalse();
                await Assert.That(kvp.Key.Contains("email", StringComparison.OrdinalIgnoreCase)).IsFalse();
                await Assert.That(kvp.Value ?? string.Empty).DoesNotContain(accountIdValue, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static FakeProcessHost CreateEchoProcessHost(FakeTimeProvider time) =>
        new(time, _ => new FakeProcessSessionScript
        {
            ExitAfterInitialOutput = false,
            StdinResponder = static (line, _) => ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([line]),
        });

    private static InMemoryHarnessDriver CreateEchoDriver(AgentProviderId provider, string replyText) =>
        CreateQuotaDriver(provider, (sessionId, lineNo, ts) => BuildSuccessTurnEvents(sessionId, lineNo, ts, replyText));

    private static InMemoryHarnessDriver CreateQuotaDriver(
        AgentProviderId provider,
        Func<SessionId, ulong, DateTimeOffset, IReadOnlyList<AgentEvent>> eventFactory)
    {
        InMemoryHarnessDriver driver = new(provider);
        driver.ConnectionOpened = (conn, stdin, _) =>
        {
            conn.SendPromptHandler = (_, sendKey, ct) =>
                stdin.WriteLineAsync(Encoding.UTF8.GetBytes(string.Concat("turn:", sendKey)), ct);
            conn.LineHandler = (lineNo, line, ts, _) =>
            {
                string text = Encoding.UTF8.GetString(line.Span);
                return text.StartsWith("turn:", StringComparison.Ordinal)
                    ? ValueTask.FromResult(eventFactory(conn.Spec.SessionId, lineNo, ts))
                    : ValueTask.FromResult<IReadOnlyList<AgentEvent>>([]);
            };
        };
        return driver;
    }

    private static AgentEvent[] BuildSuccessTurnEvents(SessionId sessionId, ulong lineNo, DateTimeOffset ts, string text) =>
    [
        new TurnEvent { SessionId = sessionId, JournalEpoch = "j1", TurnId = $"t-{lineNo}", IsCompleted = false, EventId = $"ts-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
        new TranscriptItemEvent { SessionId = sessionId, JournalEpoch = "j1", ItemId = $"i-{lineNo}", Kind = "assistant_text", IsCompleted = true, Text = text, EventId = $"ti-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
        new TurnEvent { SessionId = sessionId, JournalEpoch = "j1", TurnId = $"t-{lineNo}", IsCompleted = true, Outcome = TurnOutcome.Success, EventId = $"te-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
    ];

    private static SessionRuntime CreateRuntime(
        string tempRoot,
        AgentProviderId provider,
        string sessionIdValue,
        InMemoryHarnessDriver driver,
        FakeProcessHost host,
        FakeTimeProvider time,
        IAccountPool? pool,
        IAccountCredentialStore? credentialStore,
        bool allowSwitchOnResume = false,
        bool allowPreOutputFailover = false,
        AccountId? accountId = null)
    {
        InMemorySessionStore store = new();
        SessionId sessionId = new(sessionIdValue);
        return new SessionRuntime(new SessionRuntimeOptions
        {
            InitialSnapshot = SessionTestFixtures.CreateSnapshot(sessionId, provider, SessionState.AsleepIdle, time.GetUtcNow(), lastSequence: 0) with { AccountId = accountId },
            Driver = driver,
            ProcessHost = host,
            Journal = store,
            Registry = store,
            PermissionPolicy = new CompiledToolPermissionPolicy(new ToolPolicySpec(), tempRoot, new ToolPolicyCompiler(), provider),
            WorkingDirectory = tempRoot,
            ConfigDirectory = Path.Combine(tempRoot, sessionIdValue, "config"),
            TempDirectory = Path.Combine(tempRoot, sessionIdValue, "tmp"),
            SystemPromptSnapshot = "test prompt",
            AccountId = accountId,
            AccountPool = pool,
            AccountCredentialStore = credentialStore,
            AllowAccountSwitchOnResume = allowSwitchOnResume,
            AllowPreOutputAccountFailover = allowPreOutputFailover,
            TimeProvider = time,
            SessionStateRootDirectory = tempRoot,
        });
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), string.Concat("agentsdk-acct-", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectorySafe(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record MetricSample(string InstrumentName, IReadOnlyDictionary<string, string?> Tags);
}
