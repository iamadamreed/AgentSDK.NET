using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Resilience;

namespace AgentSdk.WorkQueue;

/// <summary>
/// Configuration bounds, retry backoff, and optional resilience gates for <see cref="InMemoryWorkQueue"/>.
/// </summary>
public sealed record InMemoryWorkQueueOptions
{
    /// <summary>Gets the maximum number of queued (active plus waiting) work items accepted before rejecting new enqueues.</summary>
    public int MaxQueueDepth { get; init; } = 10_000;

    /// <summary>Gets the retention duration for memoized completed idempotency keys.</summary>
    public TimeSpan CompletedIdempotencyTtl { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Gets the maximum number of dead-letter advisories retained before evicting the oldest entries.</summary>
    public int MaxDeadLetters { get; init; } = 1_000;

    /// <summary>Gets the maximum total duration a lease may stay alive from its initial issuance via progress extensions.</summary>
    public TimeSpan MaxLeaseDuration { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Gets the base delay before a nacked or expired item becomes eligible for redelivery.</summary>
    public TimeSpan BaseRedeliveryBackoff { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the maximum exponential backoff delay between redelivery attempts.</summary>
    public TimeSpan MaxRedeliveryBackoff { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets the interval at which the periodic lease reaper timer sweeps expired leases and TTL entries.</summary>
    public TimeSpan ReaperInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets the optional crash-loop circuit breaker consulted to avoid routing work to open provider circuits.</summary>
    public ICrashLoopBreaker? CrashLoopBreaker { get; init; }

    /// <summary>Gets the optional host admission controller gating dequeued work leases.</summary>
    public IHostAdmissionController? AdmissionController { get; init; }
}
