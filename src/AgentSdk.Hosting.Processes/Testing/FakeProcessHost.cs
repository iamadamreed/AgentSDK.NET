using System.Collections.Concurrent;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Hosting.Processes.Testing;

/// <summary>
/// Deterministic in-memory <see cref="IProcessHost"/> that records every launch request,
/// executes scripted handles, and simulates <see cref="TryReattachAsync"/>.
/// </summary>
public sealed class FakeProcessHost : IProcessHost
{
    private readonly TimeProvider _timeProvider;
    private readonly Func<ProcessLaunchRequest, FakeProcessSessionScript>? _defaultScriptFactory;
    private readonly ConcurrentQueue<FakeProcessSessionScript> _scriptQueue = new();
    private readonly ConcurrentDictionary<(SessionId SessionId, ulong AgentEpoch), ScriptedProcessHandle> _reattachableHandles = new();
    private readonly Lock _gate = new();
    private readonly List<ProcessLaunchRequest> _launchRequests = [];
    private readonly List<ScriptedProcessHandle> _launchedHandles = [];

    private int _nextProcessId = 10_000;

    /// <summary>
    /// Initializes a new instance of the <see cref="FakeProcessHost"/> class.
    /// </summary>
    /// <param name="timeProvider">Optional clock forwarded to created <see cref="ScriptedProcessHandle"/> instances.</param>
    /// <param name="defaultScriptFactory">Optional factory invoked when no queued script is available.</param>
    public FakeProcessHost(
        TimeProvider? timeProvider = null,
        Func<ProcessLaunchRequest, FakeProcessSessionScript>? defaultScriptFactory = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _defaultScriptFactory = defaultScriptFactory;
    }

    /// <summary>Gets a snapshot of all recorded <see cref="ProcessLaunchRequest"/> calls.</summary>
    public IReadOnlyList<ProcessLaunchRequest> LaunchRequests
    {
        get
        {
            lock (_gate)
            {
                return [.. _launchRequests];
            }
        }
    }

    /// <summary>Gets a snapshot of all <see cref="ScriptedProcessHandle"/> instances launched by this host.</summary>
    public IReadOnlyList<ScriptedProcessHandle> LaunchedHandles
    {
        get
        {
            lock (_gate)
            {
                return [.. _launchedHandles];
            }
        }
    }

    /// <summary>
    /// Enqueues a script to be returned by the next <see cref="LaunchAsync"/> call.
    /// </summary>
    /// <param name="script">The script to enqueue.</param>
    public void EnqueueScript(FakeProcessSessionScript script)
    {
        ArgumentNullException.ThrowIfNull(script);
        _scriptQueue.Enqueue(script);
    }

    /// <summary>
    /// Registers an existing handle so <see cref="TryReattachAsync"/> can return it.
    /// </summary>
    /// <param name="sessionId">The owning session identifier.</param>
    /// <param name="agentEpoch">The monotonic agent process epoch.</param>
    /// <param name="handle">The handle to expose on reattach.</param>
    public void RegisterReattachableHandle(SessionId sessionId, ulong agentEpoch, ScriptedProcessHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        _reattachableHandles[(sessionId, agentEpoch)] = handle;
    }

    /// <inheritdoc />
    public Task<IProcessHandle> LaunchAsync(ProcessLaunchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        FakeProcessSessionScript script = _scriptQueue.TryDequeue(out FakeProcessSessionScript? queued)
            ? queued
            : _defaultScriptFactory?.Invoke(request) ?? new FakeProcessSessionScript();

        int pid = script.ProcessId ?? Interlocked.Increment(ref _nextProcessId);
        ScriptedProcessHandle handle = new(pid, script, _timeProvider);

        lock (_gate)
        {
            _launchRequests.Add(request);
            _launchedHandles.Add(handle);
        }

        if (script.AllowReattach)
        {
            _reattachableHandles[(request.SessionId, request.AgentEpoch)] = handle;
        }

        return Task.FromResult<IProcessHandle>(handle);
    }

    /// <inheritdoc />
    public Task<IProcessHandle?> TryReattachAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        bool found = _reattachableHandles.TryGetValue((sessionId, agentEpoch), out ScriptedProcessHandle? handle);
        return Task.FromResult<IProcessHandle?>(found ? handle : null);
    }
}
