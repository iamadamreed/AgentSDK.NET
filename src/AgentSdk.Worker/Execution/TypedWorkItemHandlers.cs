using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Payloads;

namespace AgentSdk.Worker.Execution;

/// <summary>
/// Strongly typed handler delegates for <see cref="AgentWorkItemExecutor"/>.
/// </summary>
public sealed record TypedWorkItemHandlers
{
    /// <summary>Optional handler for <c>fx.spawn_agent</c>.</summary>
    public Func<WorkLease, SpawnAgentWorkPayload, CancellationToken, Task<WorkResult>>? OnSpawnAgent { get; init; }

    /// <summary>Optional handler for <c>fx.cancel_agent</c>.</summary>
    public Func<WorkLease, CancelAgentWorkPayload, CancellationToken, Task<WorkResult>>? OnCancelAgent { get; init; }

    /// <summary>Optional handler for <c>fx.evaluate_gate</c>.</summary>
    public Func<WorkLease, EvaluateGateWorkPayload, CancellationToken, Task<WorkResult>>? OnEvaluateGate { get; init; }

    /// <summary>Optional handler for <c>fx.park_for_human</c>.</summary>
    public Func<WorkLease, ParkForHumanWorkPayload, CancellationToken, Task<WorkResult>>? OnParkForHuman { get; init; }

    /// <summary>Optional handler for <c>fx.escalate</c>.</summary>
    public Func<WorkLease, EscalateWorkPayload, CancellationToken, Task<WorkResult>>? OnEscalate { get; init; }

    /// <summary>Optional handler for <c>fx.complete_run</c>.</summary>
    public Func<WorkLease, CompleteRunWorkPayload, CancellationToken, Task<WorkResult>>? OnCompleteRun { get; init; }

    /// <summary>Optional handler for <c>subagent.spawn</c> and <c>spawn_subagent</c>.</summary>
    public Func<WorkLease, SubagentSpawnWorkPayload, CancellationToken, Task<WorkResult>>? OnSubagentSpawn { get; init; }

    /// <summary>Optional handler for <c>subagent.fork</c> and <c>fork_subagent</c>.</summary>
    public Func<WorkLease, SubagentForkWorkPayload, CancellationToken, Task<WorkResult>>? OnSubagentFork { get; init; }

    /// <summary>Optional handler for <c>subagent.barrier_wake</c> and <c>barrier_wake</c>.</summary>
    public Func<WorkLease, SubagentBarrierWakeWorkPayload, CancellationToken, Task<WorkResult>>? OnSubagentBarrierWake { get; init; }

    /// <summary>Optional handler for <c>session.wake_inbox</c> and <c>inbox_wake</c>.</summary>
    public Func<WorkLease, WakeInboxWorkPayload, CancellationToken, Task<WorkResult>>? OnWakeInbox { get; init; }

    /// <summary>Optional handler for <c>session.resolve_interaction</c>.</summary>
    public Func<WorkLease, ResolveInteractionWorkPayload, CancellationToken, Task<WorkResult>>? OnResolveInteraction { get; init; }

    /// <summary>Optional fallback handler receiving raw JSON for unrecognized payload types.</summary>
    public Func<WorkLease, string, CancellationToken, Task<WorkResult>>? OnFallback { get; init; }
}
