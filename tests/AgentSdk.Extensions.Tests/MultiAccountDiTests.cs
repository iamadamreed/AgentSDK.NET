using System.Text;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Hosting.Processes.Accounts;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Session.Accounts;
using AgentSdk.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Extensions.Tests;

public sealed class MultiAccountDiTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 24, 5, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task AddAgentSdk_Resolves_Registered_AccountPool_And_AccountCredentialStore_Into_DirectAgentClient()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), string.Concat("agentsdk-di-acct-", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(tempRoot);
        try
        {
            FakeTimeProvider time = new(BaseTime);
            AgentProviderId provider = AgentProviderId.Claude;
            AccountId accountId = new("acct-di-slot");
            byte[] syntheticSecret = Encoding.UTF8.GetBytes($"synthetic-di-token-{Guid.NewGuid():N}");

            SpyAccountPool pool = new(new InMemoryAccountPool(timeProvider: time));
            pool.RegisterAccount(provider, accountId);

            InMemoryAccountCredentialStore innerStore = new();
            innerStore.Set(new AccountAuthMaterial
            {
                Provider = provider,
                AccountId = accountId,
                Kind = AccountAuthKind.StaticOAuthToken,
                SecretBytes = syntheticSecret,
            });
            SpyCredentialStore credentialStore = new(innerStore);

            InMemoryHarnessDriver driver = CreateEchoDriver(provider);
            FakeProcessHost processHost = new(time, _ => new FakeProcessSessionScript
            {
                ExitAfterInitialOutput = false,
                StdinResponder = static (line, _) => ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([line]),
            });

            ServiceProvider sp = BuildServiceProvider(time, processHost, pool, credentialStore, driver, tempRoot);
            await using (sp.ConfigureAwait(false))
            {
                IAgentClient client = sp.GetRequiredService<IAgentClient>();
                IAgentSession session = await client.CreateSessionAsync(new AgentSessionOptions
                {
                    WorkingDirectory = tempRoot,
                    ProviderOverride = provider,
                }).ConfigureAwait(false);
                await using (session.ConfigureAwait(false))
                {
                    TurnResult result = await session.SendAsync("ping").ConfigureAwait(false);
                    await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
                    await Assert.That(pool.TryAcquireCalls).IsEqualTo(1);
                    await Assert.That(pool.ConfirmLaunchCalls).IsEqualTo(1);
                    await Assert.That(credentialStore.ResolveCalls).IsEqualTo(1);
                    await Assert.That(driver.PlannedSpecs.Count).IsEqualTo(1);
                    await Assert.That(driver.PlannedSpecs[0].AccountId).IsEqualTo(accountId);
                    await Assert.That(driver.PlannedSpecs[0].AccountAuth).IsNotNull();
                    await Assert.That(driver.PlannedSpecs[0].AccountAuth!.SecretBytes.ToArray().SequenceEqual(syntheticSecret)).IsTrue();
                }
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static ServiceProvider BuildServiceProvider(
        FakeTimeProvider time,
        FakeProcessHost processHost,
        SpyAccountPool pool,
        SpyCredentialStore credentialStore,
        InMemoryHarnessDriver driver,
        string tempRoot)
    {
        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IProcessHost>(processHost);
        services.AddSingleton<IAccountPool>(pool);
        services.AddSingleton<IAccountCredentialStore>(credentialStore);
        services.AddAgentSdk(options =>
        {
            options.RegisterLocalProcessHost = false;
            options.SessionStateRootDirectory = tempRoot;
        });
        services.AddHarnessDriver(_ => driver);
        return services.BuildServiceProvider();
    }

    private static InMemoryHarnessDriver CreateEchoDriver(AgentProviderId provider)
    {
        InMemoryHarnessDriver driver = new(provider);
        driver.ConnectionOpened = (conn, stdin, _) =>
        {
            conn.SendPromptHandler = (_, sendKey, ct) =>
                stdin.WriteLineAsync(Encoding.UTF8.GetBytes(string.Concat("turn:", sendKey)), ct);
            conn.LineHandler = (lineNo, line, ts, _) =>
            {
                string text = Encoding.UTF8.GetString(line.Span);
                if (!text.StartsWith("turn:", StringComparison.Ordinal))
                {
                    return ValueTask.FromResult<IReadOnlyList<AgentEvent>>([]);
                }

                SessionId sid = conn.Spec.SessionId;
                return ValueTask.FromResult<IReadOnlyList<AgentEvent>>(
                [
                    new TurnEvent { SessionId = sid, JournalEpoch = "j1", TurnId = $"t-{lineNo}", IsCompleted = false, EventId = $"ts-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
                    new TranscriptItemEvent { SessionId = sid, JournalEpoch = "j1", ItemId = $"i-{lineNo}", Kind = "assistant_text", IsCompleted = true, Text = "ok", EventId = $"ti-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
                    new TurnEvent { SessionId = sid, JournalEpoch = "j1", TurnId = $"t-{lineNo}", IsCompleted = true, Outcome = TurnOutcome.Success, EventId = $"te-{lineNo}", SourceTimestampUtc = ts, PublishedAtUtc = ts },
                ]);
            };
        };
        return driver;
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

    private sealed class SpyAccountPool(IAccountPool inner) : IAccountPool
    {
        public int TryAcquireCalls { get; private set; }
        public int ConfirmLaunchCalls { get; private set; }

        public void RegisterAccount(AgentProviderId provider, AccountId accountId, AccountStatus initialStatus = AccountStatus.Ready) =>
            inner.RegisterAccount(provider, accountId, initialStatus);

        public bool TryAcquire(
            AgentProviderId provider,
            AccountId? preferredAccountId,
            IReadOnlySet<AccountId>? excludedAccounts,
            out AccountLease? lease,
            out DateTimeOffset? earliestRetryAtUtc)
        {
            TryAcquireCalls++;
            return inner.TryAcquire(provider, preferredAccountId, excludedAccounts, out lease, out earliestRetryAtUtc);
        }

        public void ConfirmLaunchStarted(AccountLease lease)
        {
            ConfirmLaunchCalls++;
            inner.ConfirmLaunchStarted(lease);
        }

        public void Release(AccountLease lease) => inner.Release(lease);
        public void RecordQuotaObservation(QuotaObservedEvent observation) => inner.RecordQuotaObservation(observation);
        public void MarkCooldown(AgentProviderId provider, AccountId accountId, DateTimeOffset blockedUntilUtc, string? reason = null) =>
            inner.MarkCooldown(provider, accountId, blockedUntilUtc, reason);
        public void SetAccountStatus(AgentProviderId provider, AccountId accountId, AccountStatus status) =>
            inner.SetAccountStatus(provider, accountId, status);
        public IReadOnlyList<AccountPoolEntry> GetSnapshot(AgentProviderId? provider = null) => inner.GetSnapshot(provider);
    }

    private sealed class SpyCredentialStore(IAccountCredentialStore inner) : IAccountCredentialStore
    {
        public int ResolveCalls { get; private set; }

        public ValueTask<AccountAuthMaterial?> ResolveAsync(AgentProviderId provider, AccountId accountId, CancellationToken ct = default)
        {
            ResolveCalls++;
            return inner.ResolveAsync(provider, accountId, ct);
        }

        public ValueTask<IReadOnlyList<AccountId>> ListAccountsAsync(AgentProviderId provider, CancellationToken ct = default) =>
            inner.ListAccountsAsync(provider, ct);

        public ValueTask<bool> TryCommitRefreshedAsync(AccountAuthMaterial updated, string? expectedVersionTag, CancellationToken ct = default) =>
            inner.TryCommitRefreshedAsync(updated, expectedVersionTag, ct);
    }
}
