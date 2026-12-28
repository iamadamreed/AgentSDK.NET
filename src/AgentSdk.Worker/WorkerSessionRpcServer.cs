using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Mcp;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Nats.Telemetry;
using AgentSdk.Session;
using NATS.Client.Core;

namespace AgentSdk.Worker;

/// <summary>
/// Serves Core NATS session creation and per-session operation RPCs on a worker node,
/// releasing concurrency slots immediately whenever a turn completes, yields, or sleeps.
/// </summary>
public sealed class WorkerSessionRpcServer : IAsyncDisposable
{
    private const string CreateQueueGroup = "ag-workers";
    private const string HostOverloadedCode = "HOST_OVERLOADED";
    private const string NotFoundCode = "SESSION_NOT_FOUND";
    private const string InvalidRequestCode = "INVALID_REQUEST";
    private const string InternalErrorCode = "INTERNAL_ERROR";

    private readonly INatsConnection _connection;
    private readonly SubjectRegistry _subjects;
    private readonly NatsWorkerRegistry _workerRegistry;
    private readonly IAgentSerializer _serializer;
    private readonly AgentWorkerOptions _workerOptions;
    private readonly DirectAgentClient _directClient;
    private readonly ICrashLoopBreaker? _crashLoopBreaker;
    private readonly IHostAdmissionController? _admissionController;
    private readonly string _defaultWorkingDirectory;

    private readonly ConcurrentDictionary<string, OwnedSessionEntry> _ownedSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _providerCircuitKeys = new(StringComparer.Ordinal);
    private readonly List<SubscriptionPump> _globalPumps = [];
    private readonly Lock _lifecycleGate = new();

    private CancellationTokenSource? _cts;
    private int _activeTurnCount;
    private int _draining;
    private int _started;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of <see cref="WorkerSessionRpcServer"/>.
    /// </summary>
    public WorkerSessionRpcServer(
        INatsConnection connection,
        SubjectRegistry subjects,
        NatsSessionJournal journal,
        NatsSessionRegistry sessionRegistry,
        NatsWorkerRegistry workerRegistry,
        NatsCapabilityRegistry capabilityRegistry,
        NatsArtifactStore artifactStore,
        IAgentSerializer serializer,
        AgentWorkerOptions workerOptions,
        IEnumerable<IHarnessDriver> drivers,
        IProcessHost? processHost = null,
        WorkerMcpServer? mcpServer = null,
        ICrashLoopBreaker? crashLoopBreaker = null,
        IHostAdmissionController? admissionController = null,
        TimeProvider? timeProvider = null,
        IAccountCredentialStore? accountCredentialStore = null,
        IAccountPool? accountPool = null,
        IEnumerable<ISessionMcpServerProvider>? customMcpServerProviders = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(sessionRegistry);
        ArgumentNullException.ThrowIfNull(workerRegistry);
        ArgumentNullException.ThrowIfNull(capabilityRegistry);
        ArgumentNullException.ThrowIfNull(artifactStore);
        ArgumentNullException.ThrowIfNull(serializer);
        ArgumentNullException.ThrowIfNull(workerOptions);
        ArgumentNullException.ThrowIfNull(drivers);

        _connection = connection;
        _subjects = subjects;
        _workerRegistry = workerRegistry;
        _serializer = serializer;
        _workerOptions = workerOptions;
        _crashLoopBreaker = crashLoopBreaker;
        _admissionController = admissionController;
        TimeProvider effectiveTimeProvider = timeProvider ?? TimeProvider.System;
        _defaultWorkingDirectory = string.IsNullOrWhiteSpace(workerOptions.WorkingDirectoryRoot)
            ? Environment.CurrentDirectory
            : Path.GetFullPath(workerOptions.WorkingDirectoryRoot);

        string sessionStateRoot = WorkerServiceCollectionExtensions.ResolveWorkerTempPath(workerOptions, "sessions");

        _directClient = new DirectAgentClient(new DirectAgentClientOptions
        {
            CapabilityRegistry = capabilityRegistry,
            Journal = journal,
            Registry = sessionRegistry,
            ArtifactStore = artifactStore,
            Drivers = [.. drivers],
            ProcessHost = processHost,
            McpServer = mcpServer,
            CrashLoopBreaker = crashLoopBreaker,
            AdmissionController = admissionController,
            TimeProvider = effectiveTimeProvider,
            DefaultWorkingDirectory = _defaultWorkingDirectory,
            DefaultIdleSleepTimeout = workerOptions.DefaultIdleSleepTimeout,
            SessionStateRootDirectory = sessionStateRoot,
            AccountCredentialStore = accountCredentialStore,
            AccountPool = accountPool,
            DefaultCustomMcpServers = [.. workerOptions.DefaultCustomMcpServers],
            CustomMcpServerProviders = [.. workerOptions.CustomMcpServerProviders, .. (customMcpServerProviders ?? [])],
        });
    }

    /// <summary>Gets the number of turns currently executing on this worker (excluding yielded or sleeping sessions).</summary>
    public int ActiveTurnCount => Volatile.Read(ref _activeTurnCount);

    /// <summary>Gets the number of sessions currently owned by this worker.</summary>
    public int OwnedSessionCount => _ownedSessions.Count;

    /// <summary>
    /// Subscribes to the shared and worker-targeted session-create RPC subjects.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
        {
            return;
        }

        CancellationTokenSource cts = new();
        using (_lifecycleGate.EnterScope())
        {
            _cts = cts;
        }

        try
        {
            SubscriptionPump poolPump = await StartSubscriptionAsync(
                _subjects.SessionCreateSubject(),
                CreateQueueGroup,
                HandleCreateMessageAsync,
                cts.Token,
                ct).ConfigureAwait(false);
            SubscriptionPump directPump = await StartSubscriptionAsync(
                _subjects.WorkerSessionCreateSubject(_workerOptions.WorkerId),
                queueGroup: null,
                HandleCreateMessageAsync,
                cts.Token,
                ct).ConfigureAwait(false);

            using (_lifecycleGate.EnterScope())
            {
                _globalPumps.Add(poolPump);
                _globalPumps.Add(directPump);
            }
        }
        catch
        {
            Interlocked.Exchange(ref _started, 0);
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Marks the server as draining so subsequent create and send requests are rejected with <c>HOST_OVERLOADED</c>.
    /// </summary>
    public void BeginDrain()
    {
        Interlocked.Exchange(ref _draining, 1);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        BeginDrain();

        CancellationTokenSource? cts;
        List<SubscriptionPump> globalPumps;
        using (_lifecycleGate.EnterScope())
        {
            cts = _cts;
            _cts = null;
            globalPumps = [.. _globalPumps];
            _globalPumps.Clear();
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        foreach (SubscriptionPump pump in globalPumps)
        {
            await pump.DisposeAsync().ConfigureAwait(false);
        }

        List<OwnedSessionEntry> entries = [.. _ownedSessions.Values];
        _ownedSessions.Clear();
        foreach (OwnedSessionEntry entry in entries)
        {
            await entry.DisposeSubscriptionsAsync().ConfigureAwait(false);
        }

        cts?.Dispose();
        await _directClient.DisposeAsync().ConfigureAwait(false);
        _ = _workerRegistry;
    }

    private async Task HandleCreateMessageAsync(NatsMsg<byte[]> msg, CancellationToken ct)
    {
        using Activity? activity = NatsTracePropagator.StartConsumerActivity(
            "agentsdk.worker.rpc.create",
            msg.Headers);

        try
        {
            NatsSessionCreateResponse response = await ProcessCreateAsync(msg, activity, ct).ConfigureAwait(false);
            await ReplyAsync(msg, response, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            NatsSessionCreateResponse error = new(
                Snapshot: null,
                OwnerWorkerId: _workerOptions.WorkerId.Value,
                Error: MapException(ex));
            await ReplyAsync(msg, error, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<NatsSessionCreateResponse> ProcessCreateAsync(
        NatsMsg<byte[]> msg,
        Activity? activity,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _draining) != 0)
        {
            return CreateError(HostOverloadedCode, "Worker is draining and not accepting new sessions.");
        }

        if (msg.Data is not { Length: > 0 } raw)
        {
            return CreateError(InvalidRequestCode, "Session create payload was empty.");
        }

        NatsSessionCreateRequest request = _serializer.Deserialize<NatsSessionCreateRequest>(raw);
        if (!string.IsNullOrWhiteSpace(request.PreferredProvider)
            && IsProviderCircuitOpen(request.PreferredProvider))
        {
            return CreateError(HostOverloadedCode, $"Circuit breaker is open for provider '{request.PreferredProvider}'.");
        }

        AgentSessionOptions sessionOptions = BuildSessionOptions(request);
        IAgentSession session = await _directClient.CreateSessionAsync(sessionOptions, ct).ConfigureAwait(false);
        activity?.SetTag(AgentSdkDiagnostics.ConversationIdTag, session.Id.Value);

        await RegisterOwnedSessionAsync(session, ct).ConfigureAwait(false);
        return new NatsSessionCreateResponse(
            Snapshot: session.CurrentSnapshot,
            OwnerWorkerId: _workerOptions.WorkerId.Value,
            Error: null);
    }

    private AgentSessionOptions BuildSessionOptions(NatsSessionCreateRequest request)
    {
        string workingDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? _defaultWorkingDirectory
            : request.WorkingDirectory;

        return new AgentSessionOptions
        {
            SessionId = string.IsNullOrWhiteSpace(request.SessionId) ? null : new SessionId(request.SessionId),
            RunId = string.IsNullOrWhiteSpace(request.RunId) ? null : new RunId(request.RunId),
            Agent = string.IsNullOrWhiteSpace(request.AgentSlug) ? null : request.AgentSlug,
            ProviderOverride = string.IsNullOrWhiteSpace(request.PreferredProvider)
                ? null
                : new AgentProviderId(request.PreferredProvider),
            ModelOverride = string.IsNullOrWhiteSpace(request.ModelOverride) ? null : request.ModelOverride,
            EffortOverride = request.EffortOverride,
            WorkingDirectory = workingDir,
            SystemPromptOverride = string.IsNullOrWhiteSpace(request.SystemPromptOverride)
                ? null
                : request.SystemPromptOverride,
            AccountId = string.IsNullOrWhiteSpace(request.PreferredAccountId)
                ? null
                : new AccountId(request.PreferredAccountId),
            AllowAccountSwitchOnResume = request.AllowAccountSwitchOnResume,
            AllowPreOutputAccountFailover = request.AllowPreOutputAccountFailover,
            IdleSleepTimeout = request.IdleSleepTimeout ?? _workerOptions.DefaultIdleSleepTimeout,
            OutputJsonSchema = string.IsNullOrWhiteSpace(request.OutputJsonSchema) ? null : request.OutputJsonSchema,
            MaxCostUsd = request.MaxCostUsd,
            MaxCostPerTurnUsd = request.MaxCostPerTurnUsd,
            MaxTurns = request.MaxTurns,
            ParentSessionId = string.IsNullOrWhiteSpace(request.ParentSessionId)
                ? null
                : new SessionId(request.ParentSessionId),
            Depth = request.Depth,
            Metadata = request.Metadata,
            FallbackModel = string.IsNullOrWhiteSpace(request.FallbackModel) ? null : request.FallbackModel,
            MaxStepsPerTurn = request.MaxStepsPerTurn,
            DisableBuiltInTools = request.DisableBuiltInTools,
            AdditionalPathDirectories = request.AdditionalPathDirectories ?? [],
            ExtraEnvironment = request.ExtraEnvironment ?? new Dictionary<string, string>(StringComparer.Ordinal),
            DisableBackgroundTasks = request.DisableBackgroundTasks,
            ProviderOptionsJson = request.ProviderOptionsJson,
        };
    }

    private async Task RegisterOwnedSessionAsync(IAgentSession session, CancellationToken ct)
    {
        CancellationToken pumpCt = GetLifetimeToken();
        string wildcardSubject = $"{_subjects.SubjectPrefix}.session.{SubjectRegistry.SanitizeToken(session.Id.Value)}.*";
        SubscriptionPump pump = await StartSubscriptionAsync(
            wildcardSubject,
            queueGroup: null,
            (m, token) => DispatchSessionOperationAsync(session, m, token),
            pumpCt,
            ct).ConfigureAwait(false);

        OwnedSessionEntry entry = new(pump);
        if (!_ownedSessions.TryAdd(session.Id.Value, entry))
        {
            await entry.DisposeSubscriptionsAsync().ConfigureAwait(false);
        }
    }

    private Task DispatchSessionOperationAsync(IAgentSession session, NatsMsg<byte[]> msg, CancellationToken ct)
    {
        ReadOnlySpan<char> subject = msg.Subject.AsSpan();
        int lastDot = subject.LastIndexOf('.');
        ReadOnlySpan<char> op = lastDot >= 0 ? subject[(lastDot + 1)..] : subject;

        if (op.Equals("send", StringComparison.Ordinal))
        {
            return HandleSendMessageAsync(session, msg, ct);
        }

        if (op.Equals("snapshot", StringComparison.Ordinal))
        {
            return HandleSnapshotMessageAsync(session, msg, ct);
        }

        if (op.Equals("control", StringComparison.Ordinal)
            || op.Equals("fork", StringComparison.Ordinal)
            || op.Equals("close", StringComparison.Ordinal))
        {
            return HandleControlMessageAsync(session, msg, ct);
        }

        return Task.CompletedTask;
    }

    private async Task HandleSendMessageAsync(IAgentSession session, NatsMsg<byte[]> msg, CancellationToken ct)
    {
        using Activity? activity = NatsTracePropagator.StartConsumerActivity(
            "agentsdk.worker.rpc.send",
            msg.Headers);
        activity?.SetTag(AgentSdkDiagnostics.ConversationIdTag, session.Id.Value);

        try
        {
            NatsSessionSendResponse response = await ProcessSendAsync(session, msg, ct).ConfigureAwait(false);
            await ReplyAsync(msg, response, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            await ReplyAsync(msg, new NatsSessionSendResponse(null, MapException(ex)), CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private async Task<NatsSessionSendResponse> ProcessSendAsync(
        IAgentSession session,
        NatsMsg<byte[]> msg,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _draining) != 0)
        {
            return SendError(HostOverloadedCode, "Worker is draining and not accepting new turns.");
        }

        if (IsProviderCircuitOpen(session.Provider.Value))
        {
            return SendError(HostOverloadedCode, $"Circuit breaker is open for provider '{session.Provider.Value}'.");
        }

        if (msg.Data is not { Length: > 0 } raw)
        {
            return SendError(InvalidRequestCode, "Session send payload was empty.");
        }

        if (!TryAcquireTurnSlot())
        {
            return SendError(HostOverloadedCode, $"Worker reached MaxConcurrency ({_workerOptions.MaxConcurrency}).");
        }

        bool admissionHeld = false;
        try
        {
            if (_admissionController is not null)
            {
                AdmissionDecision decision = await _admissionController
                    .TryAdmitProcessAsync(_defaultWorkingDirectory, tempDirectory: null, ct)
                    .ConfigureAwait(false);
                if (!decision.Admitted)
                {
                    return SendError(HostOverloadedCode, decision.RejectionReason ?? "Host admission controller rejected turn.");
                }

                admissionHeld = true;
            }

            NatsSessionSendRequest request = _serializer.Deserialize<NatsSessionSendRequest>(raw);
            TurnResult result = await ExecuteTurnAsync(session, request, ct).ConfigureAwait(false);
            return new NatsSessionSendResponse(result, Error: null)
            {
                Snapshot = session.CurrentSnapshot,
            };
        }
        finally
        {
            if (admissionHeld)
            {
                _admissionController?.ReleaseProcessSlot();
            }

            Interlocked.Decrement(ref _activeTurnCount);
        }
    }

    private async Task<TurnResult> ExecuteTurnAsync(
        IAgentSession session,
        NatsSessionSendRequest request,
        CancellationToken ct)
    {
        PromptInput prompt = PromptInput.FromText(request.PromptText);
        SendOptions sendOptions = new()
        {
            IdempotencyKey = request.PromptKey,
            SenderId = request.SenderId,
            HopCount = request.HopCount,
        };

        if (string.IsNullOrWhiteSpace(request.ClientId))
        {
            return await session.SendAsync(prompt, sendOptions, ct).ConfigureAwait(false);
        }

        return await ExecuteStreamingTurnAsync(session, prompt, sendOptions, request.ClientId, ct)
            .ConfigureAwait(false);
    }

    private async Task<TurnResult> ExecuteStreamingTurnAsync(
        IAgentSession session,
        PromptInput prompt,
        SendOptions sendOptions,
        string clientId,
        CancellationToken ct)
    {
        TurnResultAccumulator accumulator = new(session.Id, sendOptions.IdempotencyKey ?? string.Empty);
        string liveSubject = _subjects.ClientLiveSubject(clientId);

        await foreach (AgentEvent evt in session.StreamTurnAsync(prompt, sendOptions, ct).ConfigureAwait(false))
        {
            accumulator.Observe(evt);
            if (evt is ContentDeltaEvent or FlowControlEvent)
            {
                await PublishLiveEventAsync(liveSubject, session.Id, evt, ct).ConfigureAwait(false);
            }
        }

        return accumulator.Build(session.CurrentSnapshot);
    }

    private async Task PublishLiveEventAsync(
        string liveSubject,
        SessionId sessionId,
        AgentEvent evt,
        CancellationToken ct)
    {
        string kind = evt is ContentDeltaEvent ? "delta" : "flow";
        NatsHeaders headers = NatsContentHeaders.Create(_serializer);
        headers["X-AgentSdk-Session-Id"] = sessionId.Value;
        headers["X-AgentSdk-Live-Kind"] = kind;

        await _connection
            .PublishAsync(
                liveSubject,
                evt,
                headers,
                serializer: AgentNatsSerializer<AgentEvent>.GetOrCreate(_serializer),
                cancellationToken: ct)
            .ConfigureAwait(false);
    }

    private async Task HandleSnapshotMessageAsync(IAgentSession session, NatsMsg<byte[]> msg, CancellationToken ct)
    {
        using Activity? activity = NatsTracePropagator.StartConsumerActivity(
            "agentsdk.worker.rpc.snapshot",
            msg.Headers);
        activity?.SetTag(AgentSdkDiagnostics.ConversationIdTag, session.Id.Value);

        try
        {
            NatsSessionSnapshotResponse response = new(session.CurrentSnapshot, Error: null);
            await ReplyAsync(msg, response, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    private async Task HandleControlMessageAsync(IAgentSession session, NatsMsg<byte[]> msg, CancellationToken ct)
    {
        using Activity? activity = NatsTracePropagator.StartConsumerActivity(
            "agentsdk.worker.rpc.control",
            msg.Headers);
        activity?.SetTag(AgentSdkDiagnostics.ConversationIdTag, session.Id.Value);

        try
        {
            NatsSessionControlResponse response = await ProcessControlAsync(session, msg, ct).ConfigureAwait(false);
            await ReplyAsync(msg, response, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            await ReplyAsync(msg, new NatsSessionControlResponse(false, null, MapException(ex)), CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private async Task<NatsSessionControlResponse> ProcessControlAsync(
        IAgentSession session,
        NatsMsg<byte[]> msg,
        CancellationToken ct)
    {
        if (msg.Data is not { Length: > 0 } raw)
        {
            return ControlError(InvalidRequestCode, "Session control payload was empty.");
        }

        NatsSessionControlRequest request = _serializer.Deserialize<NatsSessionControlRequest>(raw);
        string command = request.Command.Trim().ToLowerInvariant();

        return command switch
        {
            "interrupt" => await ExecuteInterruptAsync(session, ct).ConfigureAwait(false),
            "resolve" or "resolve_interaction" => await ExecuteResolveAsync(session, request.Resolution, ct).ConfigureAwait(false),
            "warm" => await ExecuteWarmAsync(session, ct).ConfigureAwait(false),
            "sleep" => await ExecuteSleepAsync(session, ct).ConfigureAwait(false),
            "fork" => await ExecuteForkAsync(session, request.Fork, ct).ConfigureAwait(false),
            "close" => await ExecuteCloseAsync(session, request.Reason, ct).ConfigureAwait(false),
            _ => ControlError(InvalidRequestCode, $"Unsupported control command '{request.Command}'."),
        };
    }

    private static async Task<NatsSessionControlResponse> ExecuteInterruptAsync(IAgentSession session, CancellationToken ct)
    {
        await session.InterruptAsync(ct).ConfigureAwait(false);
        return new NatsSessionControlResponse(true, session.CurrentSnapshot, Error: null);
    }

    private static async Task<NatsSessionControlResponse> ExecuteResolveAsync(
        IAgentSession session,
        InteractionResolution? resolution,
        CancellationToken ct)
    {
        if (resolution is null)
        {
            return ControlError(InvalidRequestCode, "Interaction resolution payload is required.");
        }

        await session.ResolveInteractionAsync(resolution, ct).ConfigureAwait(false);
        return new NatsSessionControlResponse(true, session.CurrentSnapshot, Error: null);
    }

    private static async Task<NatsSessionControlResponse> ExecuteWarmAsync(IAgentSession session, CancellationToken ct)
    {
        await session.WarmAsync(ct).ConfigureAwait(false);
        return new NatsSessionControlResponse(true, session.CurrentSnapshot, Error: null);
    }

    private static async Task<NatsSessionControlResponse> ExecuteSleepAsync(IAgentSession session, CancellationToken ct)
    {
        await session.SleepAsync(ct).ConfigureAwait(false);
        return new NatsSessionControlResponse(true, session.CurrentSnapshot, Error: null);
    }

    private async Task<NatsSessionControlResponse> ExecuteForkAsync(
        IAgentSession session,
        SessionForkOptionsDto? forkDto,
        CancellationToken ct)
    {
        SessionForkOptions options = new()
        {
            ChildSessionId = string.IsNullOrWhiteSpace(forkDto?.ChildSessionId)
                ? null
                : new SessionId(forkDto.ChildSessionId),
            AccountId = string.IsNullOrWhiteSpace(forkDto?.AccountId)
                ? null
                : new AccountId(forkDto.AccountId),
            BranchName = forkDto?.Reason,
        };

        IAgentSession child = await session.ForkAsync(options, ct).ConfigureAwait(false);
        await RegisterOwnedSessionAsync(child, ct).ConfigureAwait(false);
        return new NatsSessionControlResponse(true, child.CurrentSnapshot, Error: null);
    }

    private async Task<NatsSessionControlResponse> ExecuteCloseAsync(
        IAgentSession session,
        string? reasonText,
        CancellationToken ct)
    {
        SessionCloseReason reason = Enum.TryParse(reasonText, ignoreCase: true, out SessionCloseReason parsed)
            ? parsed
            : SessionCloseReason.Completed;

        await session.CloseAsync(reason, ct).ConfigureAwait(false);
        SessionSnapshot snapshot = session.CurrentSnapshot;

        if (_ownedSessions.TryRemove(session.Id.Value, out OwnedSessionEntry? entry))
        {
            await entry.DisposeSubscriptionsAsync().ConfigureAwait(false);
        }

        return new NatsSessionControlResponse(true, snapshot, Error: null);
    }

    private async Task<SubscriptionPump> StartSubscriptionAsync(
        string subject,
        string? queueGroup,
        Func<NatsMsg<byte[]>, CancellationToken, Task> handler,
        CancellationToken loopCt,
        CancellationToken subscribeCt)
    {
        INatsSub<byte[]> sub = await _connection
            .SubscribeCoreAsync(
                subject,
                queueGroup,
                serializer: NatsRawSerializer<byte[]>.Default,
                cancellationToken: subscribeCt)
            .ConfigureAwait(false);

        Task loopTask = PumpSubscriptionAsync(sub, handler, loopCt);
        return new SubscriptionPump(sub, loopTask);
    }

    private static async Task PumpSubscriptionAsync(
        INatsSub<byte[]> sub,
        Func<NatsMsg<byte[]>, CancellationToken, Task> handler,
        CancellationToken ct)
    {
        try
        {
            await foreach (NatsMsg<byte[]> msg in sub.Msgs.ReadAllAsync(ct).ConfigureAwait(false))
            {
                _ = handler(msg, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task ReplyAsync<TResponse>(NatsMsg<byte[]> requestMsg, TResponse response, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(requestMsg.ReplyTo))
        {
            return;
        }

        NatsHeaders headers = NatsContentHeaders.Create(_serializer);
        await _connection
            .PublishAsync(
                requestMsg.ReplyTo,
                response,
                headers,
                serializer: AgentNatsSerializer<TResponse>.GetOrCreate(_serializer),
                cancellationToken: ct)
            .ConfigureAwait(false);
    }

    private bool TryAcquireTurnSlot()
    {
        while (true)
        {
            int current = Volatile.Read(ref _activeTurnCount);
            if (current >= _workerOptions.MaxConcurrency)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _activeTurnCount, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    private bool IsProviderCircuitOpen(string providerId)
    {
        if (_crashLoopBreaker is null)
        {
            return false;
        }

        string key = _providerCircuitKeys.GetOrAdd(providerId, static id => string.Concat("provider:", id));
        return _crashLoopBreaker.GetState(key) == CircuitState.Open;
    }

    private CancellationToken GetLifetimeToken()
    {
        using (_lifecycleGate.EnterScope())
        {
            return _cts?.Token ?? CancellationToken.None;
        }
    }

    private NatsSessionCreateResponse CreateError(string code, string message) =>
        new(Snapshot: null, OwnerWorkerId: _workerOptions.WorkerId.Value, Error: new NatsRpcError(code, message));

    private static NatsSessionSendResponse SendError(string code, string message) =>
        new(Result: null, Error: new NatsRpcError(code, message));

    private static NatsSessionControlResponse ControlError(string code, string message) =>
        new(Ok: false, Snapshot: null, Error: new NatsRpcError(code, message));

    private static NatsRpcError MapException(Exception ex) => ex switch
    {
        KeyNotFoundException => new NatsRpcError(NotFoundCode, ex.Message),
        ArgumentException => new NatsRpcError(InvalidRequestCode, ex.Message),
        _ => new NatsRpcError(InternalErrorCode, ex.Message),
    };

    private sealed class SubscriptionPump(INatsSub<byte[]> subscription, Task loopTask) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await subscription.DisposeAsync().ConfigureAwait(false);
            try
            {
#pragma warning disable VSTHRD003 // Awaiting our own subscription pump loop during disposal.
                await loopTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
        }
    }

    private sealed class OwnedSessionEntry(SubscriptionPump pump)
    {
        public async Task DisposeSubscriptionsAsync()
        {
            await pump.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class TurnResultAccumulator(SessionId sessionId, string sendKey)
    {
        private string? _assistantFirst;
        private StringBuilder? _assistantText;
        private string? _deltaFirst;
        private StringBuilder? _deltaFallback;
        private string _turnId = string.Empty;
        private string _sendKey = sendKey;
        private TurnOutcome _outcome = TurnOutcome.Success;
        private string? _structuredOutputJson;
        private long _durationMs;
        private TurnUsage _usage = new();
        private string? _stopReason;
        private IReadOnlyList<string> _errors = [];
        private int? _numTurns;
        private long? _durationApiMs;
        private string? _model;
        private TurnDiagnostics? _diagnostics;

        public void Observe(AgentEvent evt)
        {
            switch (evt)
            {
                case TurnEvent turn:
                    _turnId = turn.TurnId;
                    if (!string.IsNullOrEmpty(turn.PromptKey))
                    {
                        _sendKey = turn.PromptKey;
                    }

                    if (!string.IsNullOrWhiteSpace(turn.Model))
                    {
                        _model = turn.Model;
                    }

                    if (turn.IsCompleted)
                    {
                        _outcome = turn.Outcome;
                        _durationMs = turn.DurationMs;
                        _structuredOutputJson = turn.StructuredOutputJson;
                        _stopReason = turn.StopReason;
                        _errors = turn.Errors;
                        _numTurns = turn.NumTurns;
                        _durationApiMs = turn.DurationApiMs;
                        _diagnostics = turn.Diagnostics;
                    }

                    break;

                case TranscriptItemEvent item when item.IsCompleted
                    && string.Equals(item.Kind, "assistant_text", StringComparison.Ordinal)
                    && item.ParentToolUseId is null
                    && !string.IsNullOrEmpty(item.Text):
                    AppendText(ref _assistantFirst, ref _assistantText, item.Text);
                    break;

                case ContentDeltaEvent delta when delta.Kind == ContentDeltaKind.Text
                    && delta.ParentToolUseId is null
                    && !string.IsNullOrEmpty(delta.DeltaText):
                    AppendText(ref _deltaFirst, ref _deltaFallback, delta.DeltaText);
                    break;

                case UsageObservedEvent usage:
                    ObserveUsage(usage);
                    break;
            }
        }

        private void ObserveUsage(UsageObservedEvent usage)
        {
            if (!string.IsNullOrWhiteSpace(usage.Model) && !string.Equals(usage.Model, "unknown", StringComparison.Ordinal))
            {
                _model = usage.Model;
            }

            if (usage.IsTurnTotal)
            {
                _usage = new TurnUsage
                {
                    InputTokens = usage.InputTokens,
                    OutputTokens = usage.OutputTokens,
                    CacheReadTokens = usage.CacheReadTokens,
                    CacheWriteTokens = usage.CacheWrite5mTokens + usage.CacheWrite1hTokens,
                    EstimatedCostUsd = usage.EstimatedCostUsd,
                };
            }
        }

        public TurnResult Build(SessionSnapshot snapshot) => new()
        {
            SessionId = sessionId,
            TurnId = string.IsNullOrEmpty(_turnId) ? _sendKey : _turnId,
            SendKey = _sendKey,
            Outcome = _outcome,
            ResponseText = ResolveText(_assistantFirst, _assistantText)
                ?? ResolveText(_deltaFirst, _deltaFallback)
                ?? string.Empty,
            StructuredOutputJson = _structuredOutputJson,
            DurationMs = _durationMs,
            Usage = _usage,
            PendingInteractions = [.. snapshot.PendingInteractions.Values],
            StopReason = _stopReason,
            Errors = _errors,
            NumTurns = _numTurns,
            DurationApiMs = _durationApiMs,
            Model = _model,
            Diagnostics = _diagnostics,
        };

        private static void AppendText(ref string? first, ref StringBuilder? builder, string text)
        {
            if (builder is not null)
            {
                builder.Append(text);
            }
            else if (first is null)
            {
                first = text;
            }
            else
            {
                builder = new StringBuilder(first.Length + text.Length);
                builder.Append(first).Append(text);
            }
        }

        private static string? ResolveText(string? first, StringBuilder? builder) =>
            builder is not null ? builder.ToString() : first;
    }
}
