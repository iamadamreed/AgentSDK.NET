using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;
using AgentSdk.WorkQueue.Payloads;

namespace AgentSdk.Worker.Execution;

/// <summary>
/// Default distributed <see cref="IWorkItemExecutor"/> routing Behavior Tree effects, subagent spawns/forks,
/// parallel barrier wakes, inbox wakeups, and human-gate interaction resolutions to strongly typed handlers.
/// </summary>
public sealed class AgentWorkItemExecutor : IWorkItemExecutor
{
    /// <summary>Payload type discriminator for spawning an agent turn from a Behavior Tree effect.</summary>
    public const string SpawnAgentPayloadType = "fx.spawn_agent";

    /// <summary>Payload type discriminator for cancelling an in-flight agent leaf from a Behavior Tree effect.</summary>
    public const string CancelAgentPayloadType = "fx.cancel_agent";

    /// <summary>Payload type discriminator for evaluating a stage gate from a Behavior Tree effect.</summary>
    public const string EvaluateGatePayloadType = "fx.evaluate_gate";

    /// <summary>Payload type discriminator for parking a run awaiting human input.</summary>
    public const string ParkForHumanPayloadType = "fx.park_for_human";

    /// <summary>Payload type discriminator for escalating a run to an operator.</summary>
    public const string EscalatePayloadType = "fx.escalate";

    /// <summary>Payload type discriminator for finalizing a run.</summary>
    public const string CompleteRunPayloadType = "fx.complete_run";

    /// <summary>Payload type discriminator for spawning a child subagent work item.</summary>
    public const string SubagentSpawnPayloadType = "subagent.spawn";

    /// <summary>Payload type discriminator for forking a warm-cache subagent work item.</summary>
    public const string SubagentForkPayloadType = "subagent.fork";

    /// <summary>Payload type discriminator for waking a parent session after a parallel subagent barrier completes.</summary>
    public const string SubagentBarrierWakePayloadType = "subagent.barrier_wake";

    /// <summary>Payload type discriminator for waking a session with pending inbox messages.</summary>
    public const string WakeInboxPayloadType = "session.wake_inbox";

    /// <summary>Payload type discriminator for resolving a human-gate interaction and waking a session.</summary>
    public const string ResolveInteractionPayloadType = "session.resolve_interaction";

    private readonly TypedWorkItemHandlers _handlers;
    private readonly IGovernanceLedger? _governanceLedger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="AgentWorkItemExecutor"/> with strongly typed payload handlers.
    /// </summary>
    /// <param name="handlers">Typed handler delegates for work item payload types.</param>
    /// <param name="governanceLedger">Optional governance ledger used to apply idempotent hop resets on resolution.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    public AgentWorkItemExecutor(
        TypedWorkItemHandlers handlers,
        IGovernanceLedger? governanceLedger = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        _handlers = handlers;
        _governanceLedger = governanceLedger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<WorkResult> ExecuteAsync(WorkLease lease, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ct.ThrowIfCancellationRequested();

        string rawJson = string.IsNullOrWhiteSpace(lease.Item.PayloadJson) ? "{}" : lease.Item.PayloadJson;
        WorkResult result;
        try
        {
            result = await DispatchAsync(lease, rawJson, ct).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            return Failure(lease, $"Invalid JSON payload for '{lease.Item.PayloadType}': {ex.Message}");
        }

        return result.CompletedAtUtc == default
            ? result with { CompletedAtUtc = _timeProvider.GetUtcNow() }
            : result;
    }

    private Task<WorkResult> DispatchAsync(WorkLease lease, string rawJson, CancellationToken ct) =>
        lease.Item.PayloadType switch
        {
            SpawnAgentPayloadType => InvokeAsync(
                lease, _handlers.OnSpawnAgent, WorkItemPayloadSerializer.DeserializeSpawnAgent(rawJson), ct),
            CancelAgentPayloadType => InvokeAsync(
                lease, _handlers.OnCancelAgent, WorkItemPayloadSerializer.DeserializeCancelAgent(rawJson), ct),
            EvaluateGatePayloadType => InvokeAsync(
                lease, _handlers.OnEvaluateGate, WorkItemPayloadSerializer.DeserializeEvaluateGate(rawJson), ct),
            ParkForHumanPayloadType => InvokeAsync(
                lease, _handlers.OnParkForHuman, WorkItemPayloadSerializer.DeserializeParkForHuman(rawJson), ct),
            EscalatePayloadType => InvokeAsync(
                lease, _handlers.OnEscalate, WorkItemPayloadSerializer.DeserializeEscalate(rawJson), ct),
            CompleteRunPayloadType => InvokeAsync(
                lease, _handlers.OnCompleteRun, WorkItemPayloadSerializer.DeserializeCompleteRun(rawJson), ct),
            SubagentSpawnPayloadType or "spawn_subagent" => InvokeAsync(
                lease, _handlers.OnSubagentSpawn, WorkItemPayloadSerializer.DeserializeSubagentSpawn(rawJson), ct),
            SubagentForkPayloadType or "fork_subagent" => InvokeAsync(
                lease, _handlers.OnSubagentFork, WorkItemPayloadSerializer.DeserializeSubagentFork(rawJson), ct),
            SubagentBarrierWakePayloadType or "barrier_wake" => InvokeAsync(
                lease, _handlers.OnSubagentBarrierWake, WorkItemPayloadSerializer.DeserializeSubagentBarrierWake(rawJson), ct),
            WakeInboxPayloadType or "inbox_wake" => InvokeAsync(
                lease, _handlers.OnWakeInbox, WorkItemPayloadSerializer.DeserializeWakeInbox(rawJson), ct),
            ResolveInteractionPayloadType => DispatchResolveInteractionAsync(lease, rawJson, ct),
            _ => InvokeAsync(lease, _handlers.OnFallback, rawJson, ct),
        };

    private async Task<WorkResult> DispatchResolveInteractionAsync(WorkLease lease, string rawJson, CancellationToken ct)
    {
        ResolveInteractionWorkPayload payload = WorkItemPayloadSerializer.DeserializeResolveInteraction(rawJson);
        if (_governanceLedger is not null && payload.ResetHopCount && !string.IsNullOrWhiteSpace(payload.SessionId))
        {
            await _governanceLedger
                .ResetHopCountAsync(lease.Item.RootRunId, new SessionId(payload.SessionId), ct)
                .ConfigureAwait(false);
        }

        return await InvokeAsync(lease, _handlers.OnResolveInteraction, payload, ct).ConfigureAwait(false);
    }

    private Task<WorkResult> InvokeAsync<TPayload>(
        WorkLease lease,
        Func<WorkLease, TPayload, CancellationToken, Task<WorkResult>>? handler,
        TPayload payload,
        CancellationToken ct) =>
        handler is null
            ? Task.FromResult(Failure(lease, $"No handler configured for work item payload type '{lease.Item.PayloadType}'."))
            : handler(lease, payload, ct);

    private WorkResult Failure(WorkLease lease, string errorMessage) => new(
        lease.Item.Id,
        lease.Item.IdempotencyKey,
        Succeeded: false,
        ErrorMessage: errorMessage,
        CompletedAtUtc: _timeProvider.GetUtcNow());
}
