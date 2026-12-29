using System.Runtime.CompilerServices;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Nats.Telemetry;
using AgentSdk.WorkQueue;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;

namespace AgentSdk.Nats.Client;

/// <summary>
/// Distributed <see cref="IAgentClient"/> backed by Core NATS Request/Reply RPC, JetStream event journals,
/// and KV session/worker registries.
/// </summary>
public sealed class NatsAgentClient : IAgentClient
{
    private readonly INatsConnection _connection;
    private readonly SubjectRegistry _subjects;
    private readonly NatsSessionJournal _journal;
    private readonly NatsSessionRegistry _sessionRegistry;
    private readonly NatsWorkerRegistry _workerRegistry;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _rpcTimeout;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsAgentClient"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="subjects">Subject naming registry.</param>
    /// <param name="journal">Durable JetStream session journal.</param>
    /// <param name="sessionRegistry">Distributed session registry.</param>
    /// <param name="workerRegistry">Distributed worker registry.</param>
    /// <param name="serializer">Wire serializer for RPC payloads.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="rpcTimeout">Optional Core NATS RPC timeout; defaults to 30 seconds.</param>
    public NatsAgentClient(
        INatsConnection connection,
        SubjectRegistry subjects,
        NatsSessionJournal journal,
        NatsSessionRegistry sessionRegistry,
        NatsWorkerRegistry workerRegistry,
        IAgentSerializer serializer,
        TimeProvider? timeProvider = null,
        TimeSpan? rpcTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(sessionRegistry);
        ArgumentNullException.ThrowIfNull(workerRegistry);
        ArgumentNullException.ThrowIfNull(serializer);

        _connection = connection;
        _subjects = subjects;
        _journal = journal;
        _sessionRegistry = sessionRegistry;
        _workerRegistry = workerRegistry;
        _serializer = serializer;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _rpcTimeout = rpcTimeout ?? TimeSpan.FromSeconds(30);
    }

    /// <inheritdoc />
    public async Task<IAgentSession> CreateSessionAsync(
        AgentSessionOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        string clientId = GenerateClientId();
        NatsSessionCreateRequest request = BuildCreateRequest(options, clientId);

        NatsSessionCreateResponse response = await SendCreateRequestAsync(request, options, ct).ConfigureAwait(false);
        if (response.Error is not null)
        {
            throw MapRpcError(response.Error, options.SessionId);
        }

        if (response.Snapshot is null)
        {
            throw new FabricUnavailableException("Worker returned an empty snapshot for session creation.");
        }

        return new NatsAgentSession(
            _connection,
            _subjects,
            _journal,
            _serializer,
            response.Snapshot,
            clientId,
            _timeProvider,
            _rpcTimeout);
    }

    /// <inheritdoc />
    public async Task<IAgentSession> AttachSessionAsync(
        SessionId sessionId,
        SessionAttachOptions? options = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        SessionSnapshot? snapshot = await _sessionRegistry.GetAsync(sessionId, ct).ConfigureAwait(false);
        if (snapshot is null)
        {
            throw new SessionNotFoundException(sessionId);
        }

        bool replayHistory = options?.ReplayHistory ?? true;
        ulong afterSequence = replayHistory ? 0UL : snapshot.LastSequence;
        string clientId = GenerateClientId();

        return new NatsAgentSession(
            _connection,
            _subjects,
            _journal,
            _serializer,
            snapshot,
            clientId,
            _timeProvider,
            _rpcTimeout,
            afterSequence);
    }

    /// <inheritdoc />
    public async Task<IAgentSession> ForkSessionAsync(
        SessionId sourceSessionId,
        SessionForkOptions? options = null,
        CancellationToken ct = default)
    {
        IAgentSession parent = await AttachSessionAsync(sourceSessionId, options: null, ct).ConfigureAwait(false);
        await using (parent.ConfigureAwait(false))
        {
            return await parent.ForkAsync(options, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        IAgentSession session = await CreateSessionAsync(request.Session, ct).ConfigureAwait(false);
        try
        {
            TurnResult turn = await session.SendAsync(request.Prompt, request.SendOptions, ct).ConfigureAwait(false);
            return new AgentRunResult(turn, session.CurrentSnapshot);
        }
        finally
        {
            if (request.CloseAfterRun)
            {
                await session.CloseAsync(SessionCloseReason.Completed, CancellationToken.None).ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentEvent> StreamRunAsync(
        AgentRunRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        IAgentSession session = await CreateSessionAsync(request.Session, ct).ConfigureAwait(false);
        try
        {
            await foreach (AgentEvent evt in session.StreamTurnAsync(request.Prompt, request.SendOptions, ct).ConfigureAwait(false))
            {
                yield return evt;
            }
        }
        finally
        {
            if (request.CloseAfterRun)
            {
                await session.CloseAsync(SessionCloseReason.Completed, CancellationToken.None).ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(
        SessionFilter? filter = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _sessionRegistry.ListAsync(filter, ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<WorkerNodeInfo>> ListWorkersAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _workerRegistry.ListWorkerNodeInfosAsync(ct);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    internal static Exception MapRpcError(NatsRpcError error, SessionId? sessionId)
    {
        SessionId effectiveId = sessionId ?? new SessionId("unknown");
        return error.Code.ToUpperInvariant() switch
        {
            "NOT_FOUND" or "SESSION_NOT_FOUND" => new SessionNotFoundException(effectiveId),
            "CONFLICT" or "SESSION_CONFLICT" => new SessionConflictException(effectiveId, error.Message),
            "FABRIC_UNAVAILABLE" or "UNAVAILABLE" => new FabricUnavailableException(error.Message),
            "PERMISSION_DENIED" => new PermissionDeniedException(error.Message),
            "GOVERNANCE_VIOLATION" => new GovernanceViolationException(error.Message),
            "CAPABILITY_NOT_SUPPORTED" => new AgentSdkException(AgentErrorCode.CapabilityNotSupported, isTransient: false, error.Message),
            "QUOTA_EXCEEDED" or "QUOTA" => new AgentSdkException(AgentErrorCode.QuotaExceeded, isTransient: true, error.Message),
            "STARTUP_FAILED" => new AgentStartupException(error.Message),
            _ => new AgentSdkException(AgentErrorCode.Unknown, isTransient: false, $"{error.Code}: {error.Message}"),
        };
    }

    private static NatsSessionCreateRequest BuildCreateRequest(AgentSessionOptions options, string clientId) => new()
    {
        SessionId = options.SessionId?.Value,
        RunId = options.RunId?.Value,
        AgentSlug = options.Agent,
        PreferredProvider = options.ProviderOverride?.Value,
        ModelOverride = options.ModelOverride,
        EffortOverride = options.EffortOverride,
        WorkingDirectory = options.WorkingDirectory,
        SystemPromptOverride = options.SystemPromptOverride,
        PreferredAccountId = options.AccountId?.Value,
        AllowAccountSwitchOnResume = options.AllowAccountSwitchOnResume,
        AllowPreOutputAccountFailover = options.AllowPreOutputAccountFailover,
        IdleSleepTimeout = options.IdleSleepTimeout,
        OutputJsonSchema = options.OutputJsonSchema,
        MaxCostUsd = options.MaxCostUsd,
        MaxCostPerTurnUsd = options.MaxCostPerTurnUsd,
        MaxTurns = options.MaxTurns,
        ParentSessionId = options.ParentSessionId?.Value,
        Depth = options.Depth,
        ClientId = clientId,
        Metadata = options.Metadata is { Count: > 0 } ? options.Metadata : null,
        FallbackModel = options.FallbackModel,
        MaxStepsPerTurn = options.MaxStepsPerTurn,
        DisableBuiltInTools = options.DisableBuiltInTools,
        AdditionalPathDirectories = options.AdditionalPathDirectories.Count > 0 ? options.AdditionalPathDirectories : null,
        ExtraEnvironment = options.ExtraEnvironment.Count > 0 ? options.ExtraEnvironment : null,
        DisableBackgroundTasks = options.DisableBackgroundTasks,
        BackgroundTaskHoldTimeout = options.BackgroundTaskHoldTimeout,
        AutonomousTurnGraceWindow = options.AutonomousTurnGraceWindow,
        ProviderOptionsJson = options.ProviderOptionsJson is { Count: > 0 } ? options.ProviderOptionsJson : null,
    };

    internal static WorkerId? SelectMatchingWorker(
        IReadOnlyList<NatsWorkerHeartbeatRecord> activeWorkers,
        AgentSessionOptions options,
        string? requiredProfile = null,
        string? requiredOs = null)
    {
        if (activeWorkers.Count == 0)
        {
            return null;
        }

        NatsWorkerHeartbeatRecord? best = null;
        int bestAvailableSlots = -1;

        foreach (NatsWorkerHeartbeatRecord record in activeWorkers)
        {
            if (!IsWorkerEligible(record, options, requiredProfile, requiredOs))
            {
                continue;
            }

            int availableSlots = record.Advertisement.MaxConcurrency - record.Advertisement.ActiveSlots;
            bool isBetter = best is null
                || availableSlots > bestAvailableSlots
                || (availableSlots == bestAvailableSlots
                    && string.CompareOrdinal(record.Advertisement.WorkerId.Value, best.Advertisement.WorkerId.Value) < 0);

            if (isBetter)
            {
                best = record;
                bestAvailableSlots = availableSlots;
            }
        }

        return best?.Advertisement.WorkerId;
    }

    private static bool IsWorkerEligible(
        NatsWorkerHeartbeatRecord record,
        AgentSessionOptions options,
        string? requiredProfile,
        string? requiredOs)
    {
        WorkerCapabilityAdvertisement adv = record.Advertisement;
        if (adv.ActiveSlots >= adv.MaxConcurrency)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(requiredProfile)
            && !string.Equals(record.Profile, requiredProfile, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(requiredOs)
            && !string.Equals(record.Os, requiredOs, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (options.ProviderOverride is { } provider
            && !adv.SupportedProviders.Contains(provider))
        {
            return false;
        }

        if (options.AccountId is { } accountId
            && adv.ThrottledAccounts.Contains(accountId))
        {
            return false;
        }

        return true;
    }

    private async Task<WorkerId?> TrySelectTargetWorkerAsync(AgentSessionOptions options, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<NatsWorkerHeartbeatRecord> workers = await _workerRegistry
                .ListActiveWorkersAsync(ct)
                .ConfigureAwait(false);
            return SelectMatchingWorker(workers, options);
        }
        catch (NatsJSApiException)
        {
            return null;
        }
        catch (NatsKVException)
        {
            return null;
        }
        catch (NatsException)
        {
            return null;
        }
    }

    private async Task<NatsSessionCreateResponse> SendCreateRequestAsync(
        NatsSessionCreateRequest request,
        AgentSessionOptions options,
        CancellationToken ct)
    {
        WorkerId? targetWorker = await TrySelectTargetWorkerAsync(options, ct).ConfigureAwait(false);
        string fallbackSubject = _subjects.SessionCreateSubject();

        if (targetWorker is { } workerId)
        {
            string directSubject = _subjects.WorkerSessionCreateSubject(workerId);
            try
            {
                return await SendCreateRequestToSubjectAsync(directSubject, request, ct).ConfigureAwait(false);
            }
            catch (FabricUnavailableException ex) when (ex.InnerException is NatsNoRespondersException)
            {
                // Worker heartbeat was stale; fall back to the shared queue group.
            }
        }

        return await SendCreateRequestToSubjectAsync(fallbackSubject, request, ct).ConfigureAwait(false);
    }

    private async Task<NatsSessionCreateResponse> SendCreateRequestToSubjectAsync(
        string subject,
        NatsSessionCreateRequest request,
        CancellationToken ct)
    {
        ReadOnlyMemory<byte> payload = _serializer.Serialize(request);
        NatsHeaders headers = NatsContentHeaders.Create(_serializer);
        NatsTracePropagator.InjectCurrent(headers);

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_rpcTimeout);

        try
        {
            NatsMsg<byte[]> reply = await _connection
                .RequestAsync(
                    subject,
                    payload,
                    headers,
                    requestSerializer: NatsRawSerializer<ReadOnlyMemory<byte>>.Default,
                    replySerializer: NatsRawSerializer<byte[]>.Default,
                    cancellationToken: timeoutCts.Token)
                .ConfigureAwait(false);

            if (reply.Data is not { Length: > 0 } replyBytes)
            {
                throw new FabricUnavailableException($"Received empty RPC reply from '{subject}'.");
            }

            return _serializer.Deserialize<NatsSessionCreateResponse>(replyBytes);
        }
        catch (NatsNoRespondersException ex)
        {
            throw new FabricUnavailableException($"No worker responded on '{subject}'.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new FabricUnavailableException($"RPC request to '{subject}' timed out after {_rpcTimeout}.", ex);
        }
    }

    private static string GenerateClientId() => Guid.NewGuid().ToString("N")[..12];
}
