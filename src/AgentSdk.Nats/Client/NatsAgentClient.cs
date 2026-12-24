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
using NATS.Client.Core;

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
        NatsSessionCreateRequest request = new()
        {
            SessionId = options.SessionId?.Value,
            AgentSlug = options.Agent,
            PreferredProvider = options.ProviderOverride?.Value,
            PreferredAccountId = options.AccountId?.Value,
            WorkingDirectory = options.WorkingDirectory,
            ClientId = clientId,
        };

        NatsSessionCreateResponse response = await SendCreateRequestAsync(request, ct).ConfigureAwait(false);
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
            _ => new AgentSdkException(AgentErrorCode.Unknown, isTransient: false, $"{error.Code}: {error.Message}"),
        };
    }

    private async Task<NatsSessionCreateResponse> SendCreateRequestAsync(
        NatsSessionCreateRequest request,
        CancellationToken ct)
    {
        string subject = _subjects.SessionCreateSubject();
        byte[] payload = _serializer.Serialize(request).ToArray();
        NatsHeaders headers = NatsContentHeaders.Create(_serializer);
        NatsTracePropagator.InjectCurrent(headers);

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_rpcTimeout);

        try
        {
            NatsMsg<byte[]> reply = await _connection
                .RequestAsync<byte[], byte[]>(
                    subject,
                    payload,
                    headers,
                    requestSerializer: NatsRawSerializer<byte[]>.Default,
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
