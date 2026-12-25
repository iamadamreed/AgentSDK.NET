using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Mcp;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace AgentSdk.Nats.Orchestration;

/// <summary>
/// Durable JetStream-backed <see cref="IHumanGateBusHandler"/> publishing gates to <c>&lt;P&gt;_GATES</c>
/// for <c>DeliverPolicy.LastPerSubject</c> replay and resolving interactions via priority <c>p0</c>
/// <c>session.resolve_interaction</c> work items with optional hop-count reset.
/// </summary>
public sealed class NatsHumanGateBusHandler : IHumanGateBusHandler
{
    private const int StreamNotFoundHttpCode = 404;
    private const int ReplayBatchSize = 256;

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly IWorkQueue? _workQueue;
    private readonly IGovernanceLedger? _governanceLedger;
    private readonly NatsSessionRegistry? _sessionRegistry;
    private readonly Func<SessionId, CancellationToken, Task<RunId>>? _runIdResolver;
    private readonly Func<string> _interactionIdFactory;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsHumanGateBusHandler"/>.
    /// </summary>
    /// <param name="provisioner">Fabric provisioner owning JetStream context.</param>
    /// <param name="subjects">Subject and stream naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for gate records.</param>
    /// <param name="workQueue">Optional work queue used to enqueue <c>p0</c> <c>session.resolve_interaction</c> items.</param>
    /// <param name="governanceLedger">Optional governance ledger used when resetting hop counts on resolution.</param>
    /// <param name="sessionRegistry">Optional session registry used to resolve <see cref="RunId"/> from <see cref="SessionId"/>.</param>
    /// <param name="runIdResolver">Optional custom resolver mapping <see cref="SessionId"/> to <see cref="RunId"/>.</param>
    /// <param name="interactionIdFactory">Optional generator for durable interaction identifiers.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    public NatsHumanGateBusHandler(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        IWorkQueue? workQueue = null,
        IGovernanceLedger? governanceLedger = null,
        NatsSessionRegistry? sessionRegistry = null,
        Func<SessionId, CancellationToken, Task<RunId>>? runIdResolver = null,
        Func<string>? interactionIdFactory = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);

        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
        _workQueue = workQueue;
        _governanceLedger = governanceLedger;
        _sessionRegistry = sessionRegistry;
        _runIdResolver = runIdResolver;
        _interactionIdFactory = interactionIdFactory ?? (static () => $"gate-{Guid.NewGuid():N}"[..17]);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<HumanGateYieldResult> AskHumanAsync(
        SessionId sessionId,
        string question,
        IReadOnlyList<HumanQuestionOption>? options,
        bool allowFreeText,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);

        RunId runId = await ResolveRunIdAsync(sessionId, ct).ConfigureAwait(false);
        string interactionId = _interactionIdFactory();
        NatsHumanGateRecord record = new()
        {
            InteractionId = interactionId,
            RunId = runId.Value,
            SessionId = sessionId.Value,
            Kind = "question",
            Status = "pending",
            Title = question,
            Options = options is null ? null : [.. options],
            AllowFreeText = allowFreeText,
            CreatedAtUtc = _timeProvider.GetUtcNow(),
        };

        await PublishGateRecordAsync(runId, record, $"gate:{interactionId}:open", ct).ConfigureAwait(false);
        return new HumanGateYieldResult(
            interactionId,
            $"Recorded human question gate '{interactionId}'. Yield turn until resolved.");
    }

    /// <inheritdoc />
    public async Task<HumanGateYieldResult> SubmitPlanAsync(
        SessionId sessionId,
        string title,
        string planMarkdown,
        string? taskDagJson,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(planMarkdown);

        RunId runId = await ResolveRunIdAsync(sessionId, ct).ConfigureAwait(false);
        string interactionId = _interactionIdFactory();
        NatsHumanGateRecord record = new()
        {
            InteractionId = interactionId,
            RunId = runId.Value,
            SessionId = sessionId.Value,
            Kind = "plan_approval",
            Status = "pending",
            Title = title,
            DetailsMarkdown = planMarkdown,
            TaskDagJson = taskDagJson,
            AllowFreeText = true,
            CreatedAtUtc = _timeProvider.GetUtcNow(),
        };

        await PublishGateRecordAsync(runId, record, $"gate:{interactionId}:open", ct).ConfigureAwait(false);
        return new HumanGateYieldResult(
            interactionId,
            $"Recorded plan approval gate '{interactionId}'. Yield turn until resolved.");
    }

    /// <inheritdoc />
    public async Task<HumanGateYieldResult> RequestApprovalAsync(
        SessionId sessionId,
        string action,
        string detailsJson,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        ArgumentException.ThrowIfNullOrWhiteSpace(detailsJson);

        RunId runId = await ResolveRunIdAsync(sessionId, ct).ConfigureAwait(false);
        string interactionId = _interactionIdFactory();
        NatsHumanGateRecord record = new()
        {
            InteractionId = interactionId,
            RunId = runId.Value,
            SessionId = sessionId.Value,
            Kind = "approval",
            Status = "pending",
            Title = action,
            DetailsJson = detailsJson,
            AllowFreeText = false,
            CreatedAtUtc = _timeProvider.GetUtcNow(),
        };

        await PublishGateRecordAsync(runId, record, $"gate:{interactionId}:open", ct).ConfigureAwait(false);
        return new HumanGateYieldResult(
            interactionId,
            $"Recorded approval gate '{interactionId}'. Yield turn until resolved.");
    }

    /// <summary>
    /// Marks a gate resolved in <c>&lt;P&gt;_GATES</c> (preserving <c>allowFreeText</c> and <c>taskDagJson</c>),
    /// optionally resets the session hop counter, and enqueues a priority <c>p0</c>
    /// <c>session.resolve_interaction</c> work item even when the originating session is hibernated.
    /// </summary>
    /// <param name="runId">Root run identifier owning the gate.</param>
    /// <param name="sessionId">Originating session identifier to wake.</param>
    /// <param name="resolution">Interaction resolution payload.</param>
    /// <param name="resetHopCount">Whether to reset the session's hop count in governance state.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The updated gate record and the enqueued <c>p0</c> work item (when a work queue is configured).</returns>
    public async Task<(NatsHumanGateRecord Record, WorkItem? ResolutionWorkItem)> ResolveInteractionAsync(
        RunId runId,
        SessionId sessionId,
        InteractionResolution resolution,
        bool resetHopCount = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        if (string.IsNullOrWhiteSpace(resolution.InteractionId))
        {
            throw new ArgumentException("InteractionId must not be empty or whitespace.", nameof(resolution));
        }

        if (string.IsNullOrWhiteSpace(resolution.Outcome))
        {
            throw new ArgumentException("Outcome must not be empty or whitespace.", nameof(resolution));
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        NatsHumanGateRecord? existing = await GetGateAsync(runId, resolution.InteractionId, ct).ConfigureAwait(false);
        NatsHumanGateRecord resolved = MergeResolutionRecord(existing, runId, sessionId, resolution, resetHopCount, now);

        await PublishGateRecordAsync(runId, resolved, $"gate:{resolution.InteractionId}:resolved", ct)
            .ConfigureAwait(false);

        if (resetHopCount && _governanceLedger is not null)
        {
            await _governanceLedger.ResetHopCountAsync(runId, sessionId, ct).ConfigureAwait(false);
        }

        if (_workQueue is null)
        {
            return (resolved, null);
        }

        WorkItem workItem = BuildResolutionWorkItem(runId, sessionId, resolution, resetHopCount);
        _ = await _workQueue.EnqueueAsync(workItem, ct).ConfigureAwait(false);
        return (resolved, workItem);
    }

    private static NatsHumanGateRecord MergeResolutionRecord(
        NatsHumanGateRecord? existing,
        RunId runId,
        SessionId sessionId,
        InteractionResolution resolution,
        bool resetHopCount,
        DateTimeOffset now) =>
        existing is not null
            ? existing with
            {
                Status = "resolved",
                Outcome = resolution.Outcome,
                OptionId = resolution.OptionId,
                ResolvedBy = resolution.ResolvedBy,
                FeedbackJson = resolution.FeedbackJson,
                ResetHopCount = resetHopCount,
                ResolvedAtUtc = now,
            }
            : new NatsHumanGateRecord
            {
                InteractionId = resolution.InteractionId,
                RunId = runId.Value,
                SessionId = sessionId.Value,
                Kind = "interaction",
                Status = "resolved",
                Title = resolution.InteractionId,
                Outcome = resolution.Outcome,
                OptionId = resolution.OptionId,
                ResolvedBy = resolution.ResolvedBy,
                FeedbackJson = resolution.FeedbackJson,
                ResetHopCount = resetHopCount,
                CreatedAtUtc = now,
                ResolvedAtUtc = now,
            };

    /// <summary>
    /// Retrieves the latest durable gate record for <paramref name="runId"/> and <paramref name="interactionId"/>.
    /// </summary>
    /// <param name="runId">Root run identifier.</param>
    /// <param name="interactionId">Interaction identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The latest gate record, or <see langword="null"/> if absent.</returns>
    public async Task<NatsHumanGateRecord?> GetGateAsync(
        RunId runId,
        string interactionId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(interactionId);

        INatsJSStream? stream = await TryGetGatesStreamAsync(ct).ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }

        string subject = _subjects.GateSubject(runId, interactionId);
        NatsMsg<byte[]> msg = await stream.GetDirectAsync(
            new StreamMsgGetRequest { LastBySubj = subject },
            NatsRawSerializer<byte[]>.Default,
            ct).ConfigureAwait(false);

        if (msg.Headers?.Code == StreamNotFoundHttpCode || msg.Data is not { Length: > 0 } data)
        {
            return null;
        }

        if (msg.Headers?.Code is >= 400)
        {
            throw new FabricUnavailableException(
                $"DirectGet on '{_subjects.GatesStream}' failed for gate '{interactionId}': " +
                $"{msg.Headers.Code} {msg.Headers.MessageText}.");
        }

        return _serializer.Deserialize<NatsHumanGateRecord>(data);
    }

    /// <summary>
    /// Replays the latest record per gate subject using <see cref="ConsumerConfigDeliverPolicy.LastPerSubject"/>
    /// so late-attaching UIs observe all pending and resolved gates without losing metadata.
    /// </summary>
    /// <param name="runIdFilter">Optional run identifier filter; <see langword="null"/> replays all runs.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The replayed gate records.</returns>
    public async Task<IReadOnlyList<NatsHumanGateRecord>> ReplayLatestGatesAsync(
        RunId? runIdFilter = null,
        CancellationToken ct = default)
    {
        INatsJSStream? stream = await TryGetGatesStreamAsync(ct).ConfigureAwait(false);
        if (stream is null || stream.Info.State.Messages == 0)
        {
            return [];
        }

        string filterSubject = runIdFilter is { } runId
            ? $"{_subjects.SubjectPrefix}.gate.{SubjectRegistry.SanitizeToken(runId.Value)}.*"
            : _subjects.GatesAllWildcard();
        string consumerName = $"gate-replay-{Guid.NewGuid():N}";
        ConsumerConfig config = new(consumerName)
        {
            DeliverPolicy = ConsumerConfigDeliverPolicy.LastPerSubject,
            FilterSubject = filterSubject,
            AckPolicy = ConsumerConfigAckPolicy.None,
            InactiveThreshold = TimeSpan.FromSeconds(10),
        };

        INatsJSConsumer consumer = await stream.CreateOrUpdateConsumerAsync(config, ct).ConfigureAwait(false);
        try
        {
            return await DrainConsumerAsync(consumer, ct).ConfigureAwait(false);
        }
        finally
        {
            await DeleteConsumerBestEffortAsync(stream, consumerName).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<NatsHumanGateRecord>> DrainConsumerAsync(
        INatsJSConsumer consumer,
        CancellationToken ct)
    {
        List<NatsHumanGateRecord> records = [];
        while (true)
        {
            int fetched = 0;
            await foreach (INatsJSMsg<byte[]> msg in consumer
                .FetchNoWaitAsync(new NatsJSFetchOpts { MaxMsgs = ReplayBatchSize, Expires = TimeSpan.FromSeconds(1) }, NatsRawSerializer<byte[]>.Default, ct)
                .ConfigureAwait(false))
            {
                fetched++;
                if (msg.Data is { Length: > 0 } data)
                {
                    records.Add(_serializer.Deserialize<NatsHumanGateRecord>(data));
                }
            }

            if (fetched < ReplayBatchSize)
            {
                break;
            }
        }

        records.Sort(static (a, b) => a.CreatedAtUtc.CompareTo(b.CreatedAtUtc));
        return records;
    }

    private async Task PublishGateRecordAsync(
        RunId runId,
        NatsHumanGateRecord record,
        string msgId,
        CancellationToken ct)
    {
        string subject = _subjects.GateSubject(runId, record.InteractionId);
        byte[] payload = _serializer.Serialize(record).ToArray();
        NatsHeaders headers = NatsContentHeaders.Create(_serializer, msgId);

        PubAckResponse ack = await _provisioner.JetStream
            .PublishAsync(
                subject,
                payload,
                NatsRawSerializer<byte[]>.Default,
                new NatsJSPubOpts { MsgId = msgId },
                headers,
                ct)
            .ConfigureAwait(false);
        ack.EnsureSuccess();
    }

    private async Task<RunId> ResolveRunIdAsync(SessionId sessionId, CancellationToken ct)
    {
        if (_runIdResolver is not null)
        {
            return await _runIdResolver(sessionId, ct).ConfigureAwait(false);
        }

        if (_sessionRegistry is not null)
        {
            SessionSnapshot? snapshot = await _sessionRegistry.GetAsync(sessionId, ct).ConfigureAwait(false);
            if (snapshot?.RunId is { } runId)
            {
                return runId;
            }
        }

        return new RunId(sessionId.Value);
    }

    private async Task<INatsJSStream?> TryGetGatesStreamAsync(CancellationToken ct)
    {
        try
        {
            return await _provisioner.JetStream
                .GetStreamAsync(_subjects.GatesStream, request: null, ct)
                .ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == StreamNotFoundHttpCode)
        {
            return null;
        }
    }

    private static async Task DeleteConsumerBestEffortAsync(INatsJSStream stream, string consumerName)
    {
        try
        {
            _ = await stream.DeleteConsumerAsync(consumerName, CancellationToken.None).ConfigureAwait(false);
        }
        catch (NatsJSApiException)
        {
            // Best-effort ephemeral consumer cleanup.
        }
        catch (NatsException)
        {
            // Best-effort ephemeral consumer cleanup.
        }
    }

    private static WorkItem BuildResolutionWorkItem(
        RunId runId,
        SessionId sessionId,
        InteractionResolution resolution,
        bool resetHopCount)
    {
        string idempotencyKey = $"resolve-{runId.Value}-{resolution.InteractionId}";
        string payloadJson = EncodeResolutionPayload(runId, sessionId, resolution, resetHopCount);
        return new WorkItem
        {
            Id = idempotencyKey,
            IdempotencyKey = idempotencyKey,
            RootRunId = runId,
            Lane = WorkPriorityLane.P0Interactive,
            RoutingMode = RoutingMode.CapabilityPool,
            PayloadType = "session.resolve_interaction",
            PayloadJson = payloadJson,
        };
    }

    private static string EncodeResolutionPayload(
        RunId runId,
        SessionId sessionId,
        InteractionResolution resolution,
        bool resetHopCount)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("runId"u8, runId.Value);
            writer.WriteString("sessionId"u8, sessionId.Value);
            writer.WriteString("interactionId"u8, resolution.InteractionId);
            writer.WriteString("outcome"u8, resolution.Outcome);
            writer.WriteString("optionId"u8, resolution.OptionId);
            writer.WriteString("resolvedBy"u8, resolution.ResolvedBy);
            writer.WriteString("feedbackJson"u8, resolution.FeedbackJson);
            writer.WriteBoolean("resetHopCount"u8, resetHopCount);
            writer.WriteEndObject();
            writer.Flush();
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }
}
