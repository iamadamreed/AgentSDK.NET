using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;

namespace AgentSdk.Worker.Execution;

/// <summary>
/// Default distributed <see cref="IWorkItemExecutor"/> routing statechart effects, subagent spawns/forks,
/// inbox wakeups, and human-gate interaction resolutions to injectable handlers.
/// </summary>
public sealed class AgentWorkItemExecutor : IWorkItemExecutor
{
    /// <summary>Payload type discriminator for spawning an agent turn from a statechart effect.</summary>
    public const string SpawnAgentPayloadType = "fx.spawn_agent";

    /// <summary>Payload type discriminator for evaluating a stage gate from a statechart effect.</summary>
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

    /// <summary>Payload type discriminator for waking a session with pending inbox messages.</summary>
    public const string WakeInboxPayloadType = "session.wake_inbox";

    /// <summary>Payload type discriminator for resolving a human-gate interaction and waking a session.</summary>
    public const string ResolveInteractionPayloadType = "session.resolve_interaction";

    private readonly Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? _onSpawnAgent;
    private readonly Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? _onEvaluateGate;
    private readonly Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? _onParkForHuman;
    private readonly Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? _onEscalate;
    private readonly Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? _onCompleteRun;
    private readonly Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? _onSubagentSpawn;
    private readonly Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? _onSubagentFork;
    private readonly Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? _onWakeInbox;
    private readonly Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? _onResolveInteraction;
    private readonly Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? _onFallback;
    private readonly IGovernanceLedger? _governanceLedger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="AgentWorkItemExecutor"/>.
    /// </summary>
    /// <param name="onSpawnAgent">Handler for <c>fx.spawn_agent</c>.</param>
    /// <param name="onEvaluateGate">Handler for <c>fx.evaluate_gate</c>.</param>
    /// <param name="onParkForHuman">Handler for <c>fx.park_for_human</c>.</param>
    /// <param name="onEscalate">Handler for <c>fx.escalate</c>.</param>
    /// <param name="onCompleteRun">Handler for <c>fx.complete_run</c>.</param>
    /// <param name="onSubagentSpawn">Handler for <c>subagent.spawn</c>.</param>
    /// <param name="onSubagentFork">Handler for <c>subagent.fork</c>.</param>
    /// <param name="onWakeInbox">Handler for <c>session.wake_inbox</c>.</param>
    /// <param name="onResolveInteraction">Handler for <c>session.resolve_interaction</c>.</param>
    /// <param name="onFallback">Optional fallback handler for custom payload types.</param>
    /// <param name="governanceLedger">Optional governance ledger used to apply idempotent hop resets on resolution.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    public AgentWorkItemExecutor(
        Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? onSpawnAgent = null,
        Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? onEvaluateGate = null,
        Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? onParkForHuman = null,
        Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? onEscalate = null,
        Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? onCompleteRun = null,
        Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? onSubagentSpawn = null,
        Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? onSubagentFork = null,
        Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? onWakeInbox = null,
        Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? onResolveInteraction = null,
        Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? onFallback = null,
        IGovernanceLedger? governanceLedger = null,
        TimeProvider? timeProvider = null)
    {
        _onSpawnAgent = onSpawnAgent;
        _onEvaluateGate = onEvaluateGate;
        _onParkForHuman = onParkForHuman;
        _onEscalate = onEscalate;
        _onCompleteRun = onCompleteRun;
        _onSubagentSpawn = onSubagentSpawn;
        _onSubagentFork = onSubagentFork;
        _onWakeInbox = onWakeInbox;
        _onResolveInteraction = onResolveInteraction;
        _onFallback = onFallback;
        _governanceLedger = governanceLedger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<WorkResult> ExecuteAsync(WorkLease lease, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ct.ThrowIfCancellationRequested();

        string rawJson = string.IsNullOrWhiteSpace(lease.Item.PayloadJson) ? "{}" : lease.Item.PayloadJson;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawJson);
        }
        catch (JsonException ex)
        {
            return Failure(lease, $"Invalid JSON payload for '{lease.Item.PayloadType}': {ex.Message}");
        }

        using (document)
        {
            JsonElement payload = document.RootElement;
            if (string.Equals(lease.Item.PayloadType, ResolveInteractionPayloadType, StringComparison.Ordinal))
            {
                await ApplyHopResetIfRequestedAsync(lease.Item.RootRunId, payload, ct).ConfigureAwait(false);
            }

            Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? handler =
                ResolveHandler(lease.Item.PayloadType);
            if (handler is null)
            {
                return Failure(lease, $"No handler configured for work item payload type '{lease.Item.PayloadType}'.");
            }

            WorkResult result = await handler(lease, payload, ct).ConfigureAwait(false);
            return result.CompletedAtUtc == default
                ? result with { CompletedAtUtc = _timeProvider.GetUtcNow() }
                : result;
        }
    }

    private Func<WorkLease, JsonElement, CancellationToken, Task<WorkResult>>? ResolveHandler(string payloadType) =>
        payloadType switch
        {
            SpawnAgentPayloadType => _onSpawnAgent,
            EvaluateGatePayloadType => _onEvaluateGate,
            ParkForHumanPayloadType => _onParkForHuman,
            EscalatePayloadType => _onEscalate,
            CompleteRunPayloadType => _onCompleteRun,
            SubagentSpawnPayloadType => _onSubagentSpawn,
            SubagentForkPayloadType => _onSubagentFork,
            WakeInboxPayloadType => _onWakeInbox,
            ResolveInteractionPayloadType => _onResolveInteraction,
            _ => _onFallback,
        };

    private async Task ApplyHopResetIfRequestedAsync(RunId rootRunId, JsonElement payload, CancellationToken ct)
    {
        if (_governanceLedger is null || payload.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (!payload.TryGetProperty("resetHopCount"u8, out JsonElement resetProp)
            || resetProp.ValueKind != JsonValueKind.True)
        {
            return;
        }

        if (!payload.TryGetProperty("sessionId"u8, out JsonElement sessionProp)
            || sessionProp.ValueKind != JsonValueKind.String)
        {
            return;
        }

        string? sessionId = sessionProp.GetString();
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            await _governanceLedger
                .ResetHopCountAsync(rootRunId, new SessionId(sessionId), ct)
                .ConfigureAwait(false);
        }
    }

    private WorkResult Failure(WorkLease lease, string errorMessage) => new(
        lease.Item.Id,
        lease.Item.IdempotencyKey,
        Succeeded: false,
        ErrorMessage: errorMessage,
        CompletedAtUtc: _timeProvider.GetUtcNow());
}
