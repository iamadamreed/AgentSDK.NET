using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Testing;

/// <summary>
/// Deterministic in-memory <see cref="IAgentClient"/> for unit and integration testing without spawning CLI processes.
/// </summary>
public sealed class FakeAgentClient : IAgentClient
{
    private readonly Lock _gate = new();
    private readonly ConcurrentQueue<Func<AgentRunRequest, CancellationToken, Task<AgentRunResult>>> _runHandlers = new();
    private readonly ConcurrentQueue<IReadOnlyList<AgentEvent>> _streamScripts = new();
    private readonly List<AgentRunRequest> _runRequests = [];
    private readonly List<AgentRunRequest> _streamRequests = [];
    private readonly List<AgentSessionOptions> _createdSessionOptions = [];
    private int _disposed;

    /// <summary>Gets a value indicating whether <see cref="DisposeAsync"/> has been called.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Gets or sets an optional handler invoked by <see cref="CreateSessionAsync"/>.</summary>
    public Func<AgentSessionOptions, CancellationToken, Task<IAgentSession>>? OpenSessionHandler { get; set; }

    /// <summary>Gets or sets an optional handler invoked by <see cref="AttachSessionAsync"/>.</summary>
    public Func<SessionId, SessionAttachOptions?, CancellationToken, Task<IAgentSession>>? AttachSessionHandler { get; set; }

    /// <summary>Gets or sets an optional handler invoked by <see cref="ForkSessionAsync"/>.</summary>
    public Func<SessionId, SessionForkOptions?, CancellationToken, Task<IAgentSession>>? ForkSessionHandler { get; set; }

    /// <summary>Gets or sets an optional handler invoked by <see cref="ListSessionsAsync"/>.</summary>
    public Func<SessionFilter?, CancellationToken, Task<IReadOnlyList<SessionSummary>>>? ListSessionsHandler { get; set; }

    /// <summary>Gets or sets an optional handler invoked by <see cref="ListWorkersAsync"/>.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<WorkerNodeInfo>>>? ListWorkersHandler { get; set; }

    /// <summary>Gets a snapshot of all recorded <see cref="RunAsync"/> requests.</summary>
    public IReadOnlyList<AgentRunRequest> RunRequests
    {
        get
        {
            lock (_gate)
            {
                return [.. _runRequests];
            }
        }
    }

    /// <summary>Gets a snapshot of all recorded <see cref="StreamRunAsync"/> requests.</summary>
    public IReadOnlyList<AgentRunRequest> StreamRequests
    {
        get
        {
            lock (_gate)
            {
                return [.. _streamRequests];
            }
        }
    }

    /// <summary>Gets a snapshot of all recorded <see cref="CreateSessionAsync"/> option payloads.</summary>
    public IReadOnlyList<AgentSessionOptions> CreatedSessionOptions
    {
        get
        {
            lock (_gate)
            {
                return [.. _createdSessionOptions];
            }
        }
    }

    /// <summary>
    /// Enqueues a static <see cref="AgentRunResult"/> to be returned by the next <see cref="RunAsync"/> call.
    /// </summary>
    /// <param name="result">The result to enqueue.</param>
    public void EnqueueRunResult(AgentRunResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        _runHandlers.Enqueue((_, _) => Task.FromResult(result));
    }

    /// <summary>
    /// Enqueues a dynamic handler to be invoked by the next <see cref="RunAsync"/> call.
    /// </summary>
    /// <param name="handler">The handler delegate.</param>
    public void EnqueueRunHandler(Func<AgentRunRequest, CancellationToken, Task<AgentRunResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _runHandlers.Enqueue(handler);
    }

    /// <summary>
    /// Enqueues a sequence of normalized events to be yielded by the next <see cref="StreamRunAsync"/> call.
    /// </summary>
    /// <param name="events">The ordered events to emit.</param>
    public void EnqueueStreamEvents(params AgentEvent[] events)
    {
        ArgumentNullException.ThrowIfNull(events);
        _streamScripts.Enqueue([.. events]);
    }

    /// <inheritdoc />
    public Task<IAgentSession> CreateSessionAsync(AgentSessionOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _createdSessionOptions.Add(options);
        }

        if (OpenSessionHandler is not null)
        {
            return OpenSessionHandler(options, ct);
        }

        throw new NotSupportedException("Configure OpenSessionHandler before calling CreateSessionAsync.");
    }

    /// <inheritdoc />
    public Task<IAgentSession> AttachSessionAsync(
        SessionId sessionId,
        SessionAttachOptions? options = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (AttachSessionHandler is not null)
        {
            return AttachSessionHandler(sessionId, options, ct);
        }

        throw new NotSupportedException("Configure AttachSessionHandler before calling AttachSessionAsync.");
    }

    /// <inheritdoc />
    public Task<IAgentSession> ForkSessionAsync(
        SessionId sourceSessionId,
        SessionForkOptions? options = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (ForkSessionHandler is not null)
        {
            return ForkSessionHandler(sourceSessionId, options, ct);
        }

        throw new NotSupportedException("Configure ForkSessionHandler before calling ForkSessionAsync.");
    }

    /// <inheritdoc />
    public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _runRequests.Add(request);
        }

        if (_runHandlers.TryDequeue(out Func<AgentRunRequest, CancellationToken, Task<AgentRunResult>>? handler))
        {
            return handler(request, ct);
        }

        throw new InvalidOperationException("No run result or handler was enqueued on FakeAgentClient.");
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentEvent> StreamRunAsync(
        AgentRunRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _streamRequests.Add(request);
        }

        if (!_streamScripts.TryDequeue(out IReadOnlyList<AgentEvent>? events))
        {
            throw new InvalidOperationException("No stream event script was enqueued on FakeAgentClient.");
        }

        foreach (AgentEvent agentEvent in events)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return agentEvent;
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(SessionFilter? filter = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ListSessionsHandler is not null
            ? ListSessionsHandler(filter, ct)
            : Task.FromResult<IReadOnlyList<SessionSummary>>([]);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<WorkerNodeInfo>> ListWorkersAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ListWorkersHandler is not null
            ? ListWorkersHandler(ct)
            : Task.FromResult<IReadOnlyList<WorkerNodeInfo>>([]);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Volatile.Write(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }
}
