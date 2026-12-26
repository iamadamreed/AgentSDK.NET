using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Hosting.Processes.Resilience;
using AgentSdk.Session.Accounts;
using BenchmarkDotNet.Attributes;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class AccountPoolAndBreakerBenchmarks
{
    private InMemoryAccountPool _pool = null!;
    private SlidingWindowCrashLoopBreaker _breaker = null!;
    private AccountId[] _accounts = [];

    [GlobalSetup]
    public void Setup()
    {
        _pool = new InMemoryAccountPool(new AccountPoolOptions
        {
            SoftUtilizationThreshold = 0.80,
            MaxConcurrentSessionsPerAccount = 8,
        });

        _accounts = new AccountId[8];
        for (int i = 0; i < _accounts.Length; i++)
        {
            AccountId id = new($"acct-{i}");
            _accounts[i] = id;
            _pool.RegisterAccount(AgentProviderId.Claude, id);
        }

        _breaker = new SlidingWindowCrashLoopBreaker(new CrashLoopBreakerOptions
        {
            FastCrashTripCount = 5,
        });
    }

    [Benchmark(Baseline = true)]
    public bool PoolAcquireConfirmRelease()
    {
        if (!_pool.TryAcquire(AgentProviderId.Claude, preferredAccountId: null, excludedAccounts: null, out AccountLease? lease, out _) || lease is null)
        {
            return false;
        }

        _pool.ConfirmLaunchStarted(lease);
        _pool.Release(lease);
        return true;
    }

    [Benchmark]
    public int PoolGetSnapshot() => _pool.GetSnapshot(AgentProviderId.Claude).Count;

    [Benchmark]
    public bool BreakerAcquireAndRecordSuccess()
    {
        if (!_breaker.TryAcquireAttempt("bench-key", out CircuitLease? lease, out _) || lease is null)
        {
            return false;
        }

        _breaker.RecordOutcome(lease, succeeded: true, isFastCrash: false, countsAsFailure: false);
        return true;
    }
}
