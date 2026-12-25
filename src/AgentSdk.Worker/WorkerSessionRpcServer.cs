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
    private readonly TimeProvider _timeProvider;
    private readonly string _defaultWorkingDirectory;

    private readonly ConcurrentDictionary<string, OwnedSessionEntry> _ownedSessions = new(StringComparer.Ordinal);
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
        IAccountPool? accountPool = null)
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
        _timeProvider = timeProvider ?? TimeProvider.System;
        _defaultWorkingDirectory = string.IsNullOrWhiteSpace(workerOptions.WorkingDirectoryRoot)
            ? Environment.CurrentDirectory
            : Path.GetFullPath(workerOptions.WorkingDirectoryRoot);

        string sessionStateRoot = Path.Combine(
            Path.GetTempPath(),
            "agentsdk-workers",
            SubjectRegistry.SanitizeToken(workerOptions.WorkerId.Value),
            "sessions");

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
            TimeProvider = _timeProvider,
            DefaultWorkingDirectory = _defaultWorkingDirectory,
            DefaultIdleSleepTimeout = workerOptions.DefaultIdleSleepTimeout,
            SessionStateRootDirectory = sessionStateRoot,
            AccountCredentialStore = accountCredentialStore,
            AccountPool = accountPool,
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
            MaxTurns = request.MaxTurns,
            ParentSessionId = string.IsNullOrWhiteSpace(request.ParentSessionId)
                ? null
                : new SessionId(request.ParentSessionId),
            Depth = request.Depth,
        };
    }

    private async Task RegisterOwnedSessionAsync(IAgentSession session, CancellationToken ct)
    {
        CancellationToken pumpCt = GetLifetimeToken();
        List<SubscriptionPump> pumps = new(5)
        {
            await StartSubscriptionAsync(
                _subjects.SessionOperationSubject(session.Id, "send"),
                queueGroup: null,
                (m, token) => HandleSendMessageAsync(session, m, token),
                pumpCt,
                ct).ConfigureAwait(false),
            await StartSubscriptionAsync(
                _subjects.SessionOperationSubject(session.Id, "control"),
                queueGroup: null,
                (m, token) => HandleControlMessageAsync(session, m, token),
                pumpCt,
                ct).ConfigureAwait(false),
            await StartSubscriptionAsync(
                _subjects.SessionOperationSubject(session.Id, "snapshot"),
                queueGroup: null,
                (m, token) => HandleSnapshotMessageAsync(session, m, token),
                pumpCt,
                ct).ConfigureAwait(false),
            await StartSubscriptionAsync(
                _subjects.SessionOperationSubject(session.Id, "fork"),
                queueGroup: null,
                (m, token) => HandleControlMessageAsync(session, m, token),
                pumpCt,
                ct).ConfigureAwait(false),
            await StartSubscriptionAsync(
                _subjects.SessionOperationSubject(session.Id, "close"),
                queueGroup: null,
                (m, token) => HandleControlMessageAsync(session, m, token),
                pumpCt,
                ct).ConfigureAwait(false),
        };

        OwnedSessionEntry entry = new(session, pumps);
        if (!_ownedSessions.TryAdd(session.Id.Value, entry))
        {
            await entry.DisposeSubscriptionsAsync().ConfigureAwait(false);
        }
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
            return new NatsSessionSendResponse(result, Error: null);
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

        await foreach (AgentEvent evt in session.StreamTurnAsync(prompt, sendOptions, ct).ConfigureAwait(false))
        {
            accumulator.Observe(evt);
            if (evt is ContentDeltaEvent or FlowControlEvent)
            {
                await PublishLiveEventAsync(clientId, session.Id, evt, ct).ConfigureAwait(false);
            }
        }

        return accumulator.Build(session.CurrentSnapshot);
    }

    private async Task PublishLiveEventAsync(
        string clientId,
        SessionId sessionId,
        AgentEvent evt,
        CancellationToken ct)
    {
        string kind = evt is ContentDeltaEvent ? "delta" : "flow";
        byte[] eventBytes = _serializer.Serialize(evt).ToArray();
        NatsClientLiveEnvelope envelope = new(sessionId.Value, kind, eventBytes);
        byte[] payload = _serializer.Serialize(envelope).ToArray();
        NatsHeaders headers = NatsContentHeaders.Create(_serializer);

        await _connection
            .PublishAsync(
                _subjects.ClientLiveSubject(clientId),
                payload,
                headers,
                serializer: NatsRawSerializer<byte[]>.Default,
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
            .SubscribeCoreAsync<byte[]>(
                subject,
                queueGroup,
                serializer: NatsRawSerializer<byte[]>.Default,
                cancellationToken: subscribeCt)
            .ConfigureAwait(false);

        Task loopTask = Task.Run(() => PumpSubscriptionAsync(sub, handler, loopCt), CancellationToken.None);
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
                _ = Task.Run(() => handler(msg, ct), CancellationToken.None);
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

        byte[] payload = _serializer.Serialize(response).ToArray();
        NatsHeaders headers = NatsContentHeaders.Create(_serializer);
        await _connection
            .PublishAsync(
                requestMsg.ReplyTo,
                payload,
                headers,
                serializer: NatsRawSerializer<byte[]>.Default,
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

    private bool IsProviderCircuitOpen(string providerId) =>
        _crashLoopBreaker is not null
        && _crashLoopBreaker.GetState(string.Concat("provider:", providerId)) == CircuitState.Open;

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

    private sealed class OwnedSessionEntry(IAgentSession session, List<SubscriptionPump> pumps)
    {
        public IAgentSession Session { get; } = session;

        public async Task DisposeSubscriptionsAsync()
        {
            foreach (SubscriptionPump pump in pumps)
            {
                await pump.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private sealed class TurnResultAccumulator(SessionId sessionId, string sendKey)
    {
        private readonly StringBuilder _assistantText = new();
        private readonly StringBuilder _deltaFallback = new();
        private string _turnId = string.Empty;
        private string _sendKey = sendKey;
        private TurnOutcome _outcome = TurnOutcome.Success;
        private string? _structuredOutputJson;
        private long _durationMs;
        private TurnUsage _usage = new();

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

                    if (turn.IsCompleted)
                    {
                        _outcome = turn.Outcome;
                        _durationMs = turn.DurationMs;
                        _structuredOutputJson = turn.StructuredOutputJson;
                    }

                    break;

                case TranscriptItemEvent item when item.IsCompleted
                    && string.Equals(item.Kind, "assistant_text", StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(item.Text):
                    _assistantText.Append(item.Text);
                    break;

                case ContentDeltaEvent delta when !string.IsNullOrEmpty(delta.DeltaText):
                    _deltaFallback.Append(delta.DeltaText);
                    break;

                case UsageObservedEvent usage when usage.IsTurnTotal:
                    _usage = new TurnUsage
                    {
                        InputTokens = usage.InputTokens,
                        OutputTokens = usage.OutputTokens,
                        CacheReadTokens = usage.CacheReadTokens,
                        CacheWriteTokens = usage.CacheWrite5mTokens + usage.CacheWrite1hTokens,
                        EstimatedCostUsd = usage.EstimatedCostUsd,
                    };
                    break;
            }
        }

        public TurnResult Build(SessionSnapshot snapshot) => new()
        {
            SessionId = sessionId,
            TurnId = string.IsNullOrEmpty(_turnId) ? _sendKey : _turnId,
            SendKey = _sendKey,
            Outcome = _outcome,
            ResponseText = _assistantText.Length > 0 ? _assistantText.ToString() : _deltaFallback.ToString(),
            StructuredOutputJson = _structuredOutputJson,
            DurationMs = _durationMs,
            Usage = _usage,
            PendingInteractions = [.. snapshot.PendingInteractions.Values],
        };
    }
}
