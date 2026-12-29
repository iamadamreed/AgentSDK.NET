using AgentSdk.BehaviorTree;
using AgentSdk.Capabilities.Agents;
using AgentSdk.WorkQueue;

namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Optional enrichment and affinity settings for <see cref="NatsRunCoordinator{TState, TInput}"/>
/// and <see cref="NatsBehaviorTreeRunCoordinator"/>.
/// </summary>
public sealed record NatsRunCoordinatorOptions
{
    /// <summary>
    /// Gets an optional capability registry used to enrich <see cref="SpawnAgentEffect"/> work items
    /// with placement tags, toolchains, preferred provider, and fallback providers from the agent package.
    /// </summary>
    public ICapabilityRegistry? CapabilityRegistry { get; init; }

    /// <summary>
    /// Gets the duration for which <c>resume</c> and <c>fork</c> effects enriched from step ownership
    /// are marked warm on <see cref="WorkPriorityLane.P1InFlightAndWarmForks"/>.
    /// Defaults to 5 minutes.
    /// </summary>
    public TimeSpan WarmAffinityCacheWindow { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets an optional final hook invoked after placement, capability-package, and step-ownership enrichment
    /// to customize or override each emitted <see cref="WorkItem"/> before enqueue.
    /// </summary>
    public Func<WorkItem, BehaviorEffect, CancellationToken, ValueTask<WorkItem>>? WorkItemEnricher { get; init; }
}
