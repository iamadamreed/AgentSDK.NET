using System.Buffers;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Mcp;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace AgentSdk.Nats.Collaboration;

/// <summary>
/// Distributed NATS implementation of <see cref="ISubagentBusHandler"/> that fans out
/// <c>spawn_subagent</c>, <c>fork_subagent</c>, and <c>spawn_parallel</c> across <c>&lt;P&gt;_FX</c>,
/// preserves full request metadata (<c>Brief</c>, <c>ArtifactRefs</c>, <c>Branch</c>, <c>taskPrompt</c>),
/// creates parallel barriers <b>pre-enqueue</b>, and emits the single-winner parent wake
/// (<c>Nats-Msg-Id = barrier-wake-{groupId}</c>) strictly <b>before</b> acknowledging child completion.
/// </summary>
public sealed class NatsSubagentBusHandler : ISubagentBusHandler
{
    private static readonly TimeSpan WarmForkCacheWindow = TimeSpan.FromMinutes(5);

    private readonly IWorkQueue _workQueue;
    private readonly NatsParallelBarrierStore _barrierStore;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly RunId? _defaultRunId;
    private readonly TimeProvider _timeProvider;
    private readonly string _profile;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsSubagentBusHandler"/>.
    /// </summary>
    /// <param name="workQueue">Distributed work queue backed by <c>&lt;P&gt;_FX</c>.</param>
    /// <param name="barrierStore">KV CAS parallel barrier store backed by <c>&lt;P&gt;_META</c>.</param>
    /// <param name="provisioner">Fabric provisioner providing JetStream context for exact-ID wake publishes.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe serializer backed by <c>NatsJsonContext</c>.</param>
    /// <param name="defaultRunId">Optional default root run identifier.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="profile">Optional routing profile token for emitted barrier wakes (default <c>"default"</c>).</param>
    public NatsSubagentBusHandler(
        IWorkQueue workQueue,
        NatsParallelBarrierStore barrierStore,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        RunId? defaultRunId = null,
        TimeProvider? timeProvider = null,
        string profile = "default")
    {
        ArgumentNullException.ThrowIfNull(workQueue);
        ArgumentNullException.ThrowIfNull(barrierStore);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentException.ThrowIfNullOrWhiteSpace(profile);

        _workQueue = workQueue;
        _barrierStore = barrierStore;
        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
        _defaultRunId = defaultRunId;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _profile = profile;
    }

    /// <inheritdoc />
    public async Task<SpawnSubagentResult> SpawnSubagentAsync(
        SessionId parentSessionId,
        SpawnSubagentRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Agent))
        {
            throw new ArgumentException("Subagent name must not be empty or whitespace.", nameof(request));
        }

        if (request.Brief is null)
        {
            throw new ArgumentException("Subagent brief must not be null.", nameof(request));
        }

        string childRunId = string.Concat("run-", Guid.NewGuid().ToString("N"));
        string childSessionId = string.Concat("sess-", Guid.NewGuid().ToString("N"));
        RunId rootRunId = _defaultRunId ?? new RunId(childRunId);

        WorkItem item = new()
        {
            Id = childRunId,
            IdempotencyKey = $"spawn:{parentSessionId.Value}:{childRunId}",
            RootRunId = rootRunId,
            Lane = WorkPriorityLane.P1InFlightAndWarmForks,
            PayloadType = "spawn_subagent",
            PayloadJson = BuildSpawnPayloadJson(parentSessionId, childRunId, childSessionId, request, groupId: null),
        };

        _ = await _workQueue.EnqueueAsync(item, ct).ConfigureAwait(false);
        return new SpawnSubagentResult(childRunId, childSessionId);
    }

    /// <inheritdoc />
    public async Task<ForkSubagentResult> ForkSubagentAsync(
        SessionId parentSessionId,
        string branchName,
        string taskPrompt,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);
        ArgumentNullException.ThrowIfNull(taskPrompt);

        string childSessionId = string.Concat("fork-", Guid.NewGuid().ToString("N"));
        RunId rootRunId = _defaultRunId ?? new RunId(parentSessionId.Value);
        DateTimeOffset now = _timeProvider.GetUtcNow();

        WorkItem item = new()
        {
            Id = childSessionId,
            IdempotencyKey = $"fork:{parentSessionId.Value}:{childSessionId}",
            RootRunId = rootRunId,
            Lane = WorkPriorityLane.P1InFlightAndWarmForks,
            CacheWarmUntilUtc = now + WarmForkCacheWindow,
            PayloadType = "fork_subagent",
            PayloadJson = BuildForkPayloadJson(
                parentSessionId,
                childSessionId,
                branchName,
                taskPrompt,
                artifactRefs: null,
                groupId: null),
        };

        _ = await _workQueue.EnqueueAsync(item, ct).ConfigureAwait(false);
        return new ForkSubagentResult(childSessionId);
    }

    /// <inheritdoc />
    public async Task<ParallelSpawnResult> SpawnParallelAsync(
        SessionId parentSessionId,
        IReadOnlyList<ParallelTaskSpec> tasks,
        string joinPolicy,
        int? quorum,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        if (tasks.Count == 0)
        {
            throw new ArgumentException("At least one parallel task must be specified.", nameof(tasks));
        }

        string groupId = string.Concat("grp-", Guid.NewGuid().ToString("N"));
        RunId rootRunId = _defaultRunId ?? new RunId(parentSessionId.Value);
        List<string> childIds = AllocateChildIds(tasks);

        // Pre-enqueue invariant: persist barrier.<groupId> in <P>_META before enqueueing any child.
        _ = await _barrierStore
            .CreateBarrierAsync(groupId, parentSessionId, rootRunId, childIds, joinPolicy, quorum, ct)
            .ConfigureAwait(false);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        for (int i = 0; i < tasks.Count; i++)
        {
            ParallelTaskSpec task = tasks[i];
            if (task is null)
            {
                throw new ArgumentException("Parallel task entries must not be null.", nameof(tasks));
            }

            if (string.IsNullOrWhiteSpace(task.Agent))
            {
                throw new ArgumentException("Parallel task agent must not be empty or whitespace.", nameof(tasks));
            }

            if (task.Brief is null)
            {
                throw new ArgumentException("Parallel task brief must not be null.", nameof(tasks));
            }

            WorkItem item = BuildParallelChildWorkItem(parentSessionId, rootRunId, groupId, childIds[i], task, now);
            _ = await _workQueue.EnqueueAsync(item, ct).ConfigureAwait(false);
        }

        return new ParallelSpawnResult(groupId, childIds);
    }

    /// <inheritdoc />
    public Task<string> AwaitSubagentsAsync(
        SessionId parentSessionId,
        IReadOnlyList<string> childIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(childIds);
        ct.ThrowIfCancellationRequested();

        string list = childIds.Count > 0 ? string.Join(", ", childIds) : "none";
        return Task.FromResult(
            $"{WorkerMcpServer.YieldWaitPrefix} Pending subagent completion ({list}). End turn cleanly now.");
    }

    /// <summary>
    /// Records completion of a parallel child, emits the single-winner parent wake to <c>&lt;P&gt;_FX</c>
    /// with deterministic <c>Nats-Msg-Id = barrier-wake-{groupId}</c> <b>before</b> acknowledging the child lease,
    /// and finally acknowledges <paramref name="leaseId"/>.
    /// </summary>
    /// <param name="leaseId">Active work-queue lease identifier for the completing child.</param>
    /// <param name="groupId">Owning parallel group identifier.</param>
    /// <param name="childId">Completing child identifier.</param>
    /// <param name="result">Terminal result for the child work item.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if this completion emitted the single-winner parent wake; otherwise <see langword="false"/>.</returns>
    public async Task<bool> CompleteChildAsync(
        string leaseId,
        string groupId,
        string childId,
        WorkResult result,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(childId);
        ArgumentNullException.ThrowIfNull(result);

        (bool shouldEmitWake, string? wakeMsgId, NatsBarrierState state) = await _barrierStore
            .RecordChildCompletionAsync(groupId, childId, result.Succeeded, ct)
            .ConfigureAwait(false);

        if (shouldEmitWake && wakeMsgId is not null)
        {
            await PublishBarrierWakeAsync(state, wakeMsgId, ct).ConfigureAwait(false);
        }

        _ = await _workQueue.AckAsync(leaseId, result, ct).ConfigureAwait(false);
        return shouldEmitWake;
    }

    private async Task PublishBarrierWakeAsync(NatsBarrierState state, string wakeMsgId, CancellationToken ct)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        WorkItem wakeItem = new()
        {
            Id = wakeMsgId,
            IdempotencyKey = wakeMsgId,
            RootRunId = new RunId(state.RootRunId),
            Lane = WorkPriorityLane.P0Interactive,
            PayloadType = "barrier_wake",
            PayloadJson = BuildBarrierWakePayloadJson(state),
        };

        string targetSubject = _subjects.WorkQueuePoolSubject(_profile, "any", "any", WorkPriorityLane.P0Interactive);
        NatsWorkItemEnvelope envelope = new(
            wakeItem,
            targetSubject,
            IsHostAffinity: false,
            OriginalPreferredWorkerId: null,
            EnqueuedAtUtc: now);

        ReadOnlyMemory<byte> payload = _serializer.Serialize(envelope);
        NatsHeaders headers = NatsContentHeaders.Create(_serializer, wakeMsgId);

        PubAckResponse ack = await _provisioner.JetStream
            .PublishAsync(
                targetSubject,
                payload,
                NatsRawSerializer<ReadOnlyMemory<byte>>.Default,
                new NatsJSPubOpts { MsgId = wakeMsgId },
                headers,
                ct)
            .ConfigureAwait(false);
        ack.EnsureSuccess();
    }

    private static WorkItem BuildParallelChildWorkItem(
        SessionId parentSessionId,
        RunId rootRunId,
        string groupId,
        string childId,
        ParallelTaskSpec task,
        DateTimeOffset now)
    {
        if (task.Fork)
        {
            return new WorkItem
            {
                Id = childId,
                IdempotencyKey = $"fork:{groupId}:{childId}",
                RootRunId = rootRunId,
                Lane = WorkPriorityLane.P1InFlightAndWarmForks,
                CacheWarmUntilUtc = now + WarmForkCacheWindow,
                PayloadType = "fork_subagent",
                PayloadJson = BuildForkPayloadJson(
                    parentSessionId,
                    childId,
                    task.Agent,
                    task.Brief,
                    task.ArtifactRefs,
                    groupId),
            };
        }

        SpawnSubagentRequest request = new(task.Agent, task.Brief, task.ArtifactRefs, Branch: null);
        return new WorkItem
        {
            Id = childId,
            IdempotencyKey = $"spawn:{groupId}:{childId}",
            RootRunId = rootRunId,
            Lane = WorkPriorityLane.P1InFlightAndWarmForks,
            PayloadType = "spawn_subagent",
            PayloadJson = BuildSpawnPayloadJson(parentSessionId, childId, childId, request, groupId),
        };
    }

    private static List<string> AllocateChildIds(IReadOnlyList<ParallelTaskSpec> tasks)
    {
        List<string> childIds = new(tasks.Count);
        foreach (ParallelTaskSpec task in tasks)
        {
            string prefix = task.Fork ? "fork-" : "run-";
            childIds.Add(string.Concat(prefix, Guid.NewGuid().ToString("N")));
        }

        return childIds;
    }

    private static string BuildSpawnPayloadJson(
        SessionId parentSessionId,
        string childRunId,
        string childSessionId,
        SpawnSubagentRequest request,
        string? groupId)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("agent"u8, request.Agent);
            WriteArtifactRefs(writer, request.ArtifactRefs);
            if (request.Branch is not null)
            {
                writer.WriteString("branch"u8, request.Branch);
            }

            writer.WriteString("brief"u8, request.Brief);
            writer.WriteString("childRunId"u8, childRunId);
            writer.WriteString("childSessionId"u8, childSessionId);
            if (groupId is not null)
            {
                writer.WriteString("groupId"u8, groupId);
            }

            writer.WriteString("parentSessionId"u8, parentSessionId.Value);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string BuildForkPayloadJson(
        SessionId parentSessionId,
        string childSessionId,
        string branchName,
        string taskPrompt,
        IReadOnlyList<string>? artifactRefs,
        string? groupId)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            WriteArtifactRefs(writer, artifactRefs);
            writer.WriteString("branchName"u8, branchName);
            writer.WriteString("childSessionId"u8, childSessionId);
            if (groupId is not null)
            {
                writer.WriteString("groupId"u8, groupId);
            }

            writer.WriteString("parentSessionId"u8, parentSessionId.Value);
            writer.WriteString("taskPrompt"u8, taskPrompt);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string BuildBarrierWakePayloadJson(NatsBarrierState state)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            WriteStringArrayProperty(writer, "failedChildIds", state.FailedChildIds);
            writer.WriteString("groupId"u8, state.GroupId);
            writer.WriteBoolean("isEarlyUnreachableWake"u8, state.IsEarlyUnreachableWake);
            writer.WriteString("joinPolicy"u8, state.JoinPolicy);
            writer.WriteString("parentSessionId"u8, state.ParentSessionId);
            writer.WriteNumber("requiredCount"u8, state.RequiredCount);
            WriteStringArrayProperty(writer, "succeededChildIds", state.SucceededChildIds);
            writer.WriteNumber("totalCount"u8, state.TotalCount);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteArtifactRefs(Utf8JsonWriter writer, IReadOnlyList<string>? artifactRefs)
    {
        if (artifactRefs is not { Count: > 0 })
        {
            return;
        }

        WriteStringArrayProperty(writer, "artifactRefs", artifactRefs);
    }

    private static void WriteStringArrayProperty(Utf8JsonWriter writer, string name, IReadOnlyList<string> values)
    {
        writer.WritePropertyName(name);
        writer.WriteStartArray();
        foreach (string value in values)
        {
            writer.WriteStringValue(value);
        }

        writer.WriteEndArray();
    }
}
