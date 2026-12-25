using System.Collections.Concurrent;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Mcp;

namespace AgentSdk.Session.Collaboration;

/// <summary>
/// Broker-free in-memory <see cref="ISubagentBusHandler"/> preserving full spawn/fork metadata,
/// supporting <c>all</c> and <c>quorum</c> parallel barriers (with unreachable-quorum early wakes),
/// and enforcing never-lost wake semantics on <see cref="AwaitSubagentsAsync"/>.
/// </summary>
public sealed class InMemorySubagentBusHandler : ISubagentBusHandler
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ChildRecord> _children = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BarrierRecord> _barriers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _pendingWakesByParent = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HashSet<string>> _activeWaitsByParent = new(StringComparer.Ordinal);
    private readonly Func<SessionId, SpawnSubagentRequest, CancellationToken, Task<SpawnSubagentResult>>? _spawnDelegate;
    private readonly Func<SessionId, string, string, CancellationToken, Task<ForkSubagentResult>>? _forkDelegate;
    private readonly Func<SessionId, IReadOnlyList<string>, CancellationToken, Task<string>>? _awaitDelegate;
    private readonly Action<SessionId, string, IReadOnlyList<string>, bool>? _onBarrierTriggered;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="InMemorySubagentBusHandler"/>.
    /// </summary>
    /// <param name="spawnDelegate">Optional delegate invoked to create fresh child sessions.</param>
    /// <param name="forkDelegate">Optional delegate invoked to fork the parent session.</param>
    /// <param name="awaitDelegate">Optional delegate invoked when a parent must yield for pending children.</param>
    /// <param name="onBarrierTriggered">Optional callback invoked once when a parallel barrier triggers a wake.</param>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    public InMemorySubagentBusHandler(
        Func<SessionId, SpawnSubagentRequest, CancellationToken, Task<SpawnSubagentResult>>? spawnDelegate = null,
        Func<SessionId, string, string, CancellationToken, Task<ForkSubagentResult>>? forkDelegate = null,
        Func<SessionId, IReadOnlyList<string>, CancellationToken, Task<string>>? awaitDelegate = null,
        Action<SessionId, string, IReadOnlyList<string>, bool>? onBarrierTriggered = null,
        TimeProvider? timeProvider = null)
    {
        _spawnDelegate = spawnDelegate;
        _forkDelegate = forkDelegate;
        _awaitDelegate = awaitDelegate;
        _onBarrierTriggered = onBarrierTriggered;
        _timeProvider = timeProvider ?? TimeProvider.System;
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
        ct.ThrowIfCancellationRequested();

        SpawnSubagentResult result = _spawnDelegate is not null
            ? await _spawnDelegate(parentSessionId, request, ct).ConfigureAwait(false)
            : new SpawnSubagentResult(
                string.Concat("run-", Guid.NewGuid().ToString("N")),
                string.Concat("sess-", Guid.NewGuid().ToString("N")));

        IReadOnlyList<string>? copiedRefs = request.ArtifactRefs is { Count: > 0 }
            ? [.. request.ArtifactRefs]
            : null;

        ChildRecord record = new(
            ChildId: result.SessionId,
            ParentSessionId: parentSessionId,
            RunId: result.ChildRunId,
            Agent: request.Agent,
            Brief: request.Brief,
            ArtifactRefs: copiedRefs,
            Branch: request.Branch,
            TaskPrompt: null,
            IsFork: false,
            GroupId: null,
            CreatedAtUtc: _timeProvider.GetUtcNow());

        lock (_gate)
        {
            _children[result.SessionId] = record;
        }

        return result;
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
        ct.ThrowIfCancellationRequested();

        ForkSubagentResult result = _forkDelegate is not null
            ? await _forkDelegate(parentSessionId, branchName, taskPrompt, ct).ConfigureAwait(false)
            : new ForkSubagentResult(string.Concat("fork-", Guid.NewGuid().ToString("N")));

        ChildRecord record = new(
            ChildId: result.ChildSessionId,
            ParentSessionId: parentSessionId,
            RunId: null,
            Agent: null,
            Brief: null,
            ArtifactRefs: null,
            Branch: branchName,
            TaskPrompt: taskPrompt,
            IsFork: true,
            GroupId: null,
            CreatedAtUtc: _timeProvider.GetUtcNow());

        lock (_gate)
        {
            _children[result.ChildSessionId] = record;
        }

        return result;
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
        ct.ThrowIfCancellationRequested();

        if (tasks.Count == 0)
        {
            throw new ArgumentException("At least one parallel task must be specified.", nameof(tasks));
        }

        (string normalizedPolicy, int requiredCount) = ValidateJoinPolicy(joinPolicy, quorum, tasks.Count);
        string groupId = string.Concat("grp-", Guid.NewGuid().ToString("N"));

        // Create the barrier record before spawning any child so early completions never race barrier setup.
        BarrierRecord barrier = new(groupId, parentSessionId, normalizedPolicy, requiredCount, tasks.Count);
        lock (_gate)
        {
            _barriers[groupId] = barrier;
        }

        List<string> childIds = new(tasks.Count);
        foreach (ParallelTaskSpec task in tasks)
        {
            string childId = await SpawnParallelTaskAsync(parentSessionId, groupId, task, ct).ConfigureAwait(false);
            childIds.Add(childId);
        }

        lock (_gate)
        {
            barrier.ChildIds.AddRange(childIds);
        }

        return new ParallelSpawnResult(groupId, childIds);
    }

    /// <inheritdoc />
    public async Task<string> AwaitSubagentsAsync(
        SessionId parentSessionId,
        IReadOnlyList<string> childIds,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(childIds);
        ct.ThrowIfCancellationRequested();

        bool allAlreadySatisfied = AreAwaitedChildrenSatisfied(parentSessionId, childIds);
        if (allAlreadySatisfied)
        {
            return "All awaited subagents have already completed.";
        }

        RegisterActiveWait(parentSessionId, childIds);

        if (_awaitDelegate is not null)
        {
            string yieldMessage = await _awaitDelegate(parentSessionId, childIds, ct).ConfigureAwait(false);
            return yieldMessage;
        }

        return string.Concat(WorkerMcpServer.YieldWaitPrefix, " Pending subagent completion. End turn cleanly now.");
    }

    /// <summary>
    /// Marks <paramref name="childId"/> as completed and evaluates any owning parallel barrier or parent wait.
    /// </summary>
    /// <param name="childId">Child session identifier.</param>
    /// <param name="succeeded">Whether the child succeeded.</param>
    /// <param name="summary">Optional completion summary.</param>
    /// <returns><see langword="true"/> if this completion triggered a parent wake; otherwise <see langword="false"/>.</returns>
    public bool CompleteChild(string childId, bool succeeded = true, string? summary = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(childId);

        bool triggeredWake = false;
        SessionId parentSessionId = default;
        string? groupId = null;
        bool earlyUnreachable = false;
        IReadOnlyList<string> completedSnapshot = [];

        lock (_gate)
        {
            if (!_children.TryGetValue(childId, out ChildRecord? child))
            {
                throw new KeyNotFoundException($"Child subagent '{childId}' was not found.");
            }

            if (child.Completed)
            {
                return false;
            }

            child.MarkCompleted(succeeded, summary, _timeProvider.GetUtcNow());
            parentSessionId = child.ParentSessionId;

            if (child.GroupId is not null && _barriers.TryGetValue(child.GroupId, out BarrierRecord? barrier))
            {
                groupId = barrier.GroupId;
                (triggeredWake, earlyUnreachable, completedSnapshot) = RecordBarrierOutcomeLocked(barrier, childId, succeeded);
                if (triggeredWake)
                {
                    AddPendingWakeLocked(barrier.ParentSessionId, string.Concat("barrier:", barrier.GroupId));
                }
            }
            else if (IsChildAwaitedLocked(child.ParentSessionId, childId))
            {
                triggeredWake = true;
                AddPendingWakeLocked(child.ParentSessionId, string.Concat("child:", childId));
            }
        }

        if (triggeredWake && groupId is not null)
        {
            _onBarrierTriggered?.Invoke(parentSessionId, groupId, completedSnapshot, earlyUnreachable);
        }

        return triggeredWake;
    }

    /// <summary>
    /// Attempts to inspect full recorded metadata for a spawned or forked child subagent.
    /// </summary>
    /// <param name="childId">Child session identifier.</param>
    /// <param name="agent">Agent slug (if spawned fresh).</param>
    /// <param name="brief">Task brief (if spawned fresh).</param>
    /// <param name="artifactRefs">Optional artifact references.</param>
    /// <param name="branch">Optional branch name.</param>
    /// <param name="taskPrompt">Optional fork task prompt.</param>
    /// <param name="isFork">Whether the child was forked.</param>
    /// <returns><see langword="true"/> if found; otherwise <see langword="false"/>.</returns>
    public bool TryGetSpawnedChild(
        string childId,
        out string? agent,
        out string? brief,
        out IReadOnlyList<string>? artifactRefs,
        out string? branch,
        out string? taskPrompt,
        out bool isFork)
    {
        lock (_gate)
        {
            if (_children.TryGetValue(childId, out ChildRecord? record))
            {
                agent = record.Agent;
                brief = record.Brief;
                artifactRefs = record.ArtifactRefs;
                branch = record.Branch;
                taskPrompt = record.TaskPrompt;
                isFork = record.IsFork;
                return true;
            }
        }

        agent = null;
        brief = null;
        artifactRefs = null;
        branch = null;
        taskPrompt = null;
        isFork = false;
        return false;
    }

    /// <summary>
    /// Attempts to inspect the current state of a parallel join barrier.
    /// </summary>
    /// <param name="groupId">Parallel group identifier.</param>
    /// <param name="joinPolicy">Normalized join policy (<c>"all"</c> or <c>"quorum"</c>).</param>
    /// <param name="requiredCount">Required child count.</param>
    /// <param name="totalCount">Total child count.</param>
    /// <param name="succeededCount">Succeeded child count.</param>
    /// <param name="failedCount">Failed child count.</param>
    /// <param name="wakeEmitted">Whether the single-winner wake has been emitted.</param>
    /// <param name="isEarlyUnreachable">Whether the wake fired early due to unreachable quorum.</param>
    /// <returns><see langword="true"/> if the barrier exists; otherwise <see langword="false"/>.</returns>
    public bool TryGetBarrierSnapshot(
        string groupId,
        out string joinPolicy,
        out int requiredCount,
        out int totalCount,
        out int succeededCount,
        out int failedCount,
        out bool wakeEmitted,
        out bool isEarlyUnreachable)
    {
        lock (_gate)
        {
            if (_barriers.TryGetValue(groupId, out BarrierRecord? barrier))
            {
                joinPolicy = barrier.JoinPolicy;
                requiredCount = barrier.RequiredCount;
                totalCount = barrier.TotalCount;
                succeededCount = barrier.Succeeded.Count;
                failedCount = barrier.Failed.Count;
                wakeEmitted = barrier.WakeEmitted;
                isEarlyUnreachable = barrier.IsEarlyUnreachableWake;
                return true;
            }
        }

        joinPolicy = string.Empty;
        requiredCount = 0;
        totalCount = 0;
        succeededCount = 0;
        failedCount = 0;
        wakeEmitted = false;
        isEarlyUnreachable = false;
        return false;
    }

    /// <summary>
    /// Consumes and returns all pending wake tokens accumulated for <paramref name="parentSessionId"/>.
    /// </summary>
    /// <param name="parentSessionId">Parent session identifier.</param>
    /// <returns>Pending wake tokens in snapshot order.</returns>
    public IReadOnlyList<string> ConsumePendingWakes(SessionId parentSessionId)
    {
        lock (_gate)
        {
            if (!_pendingWakesByParent.TryGetValue(parentSessionId.Value, out HashSet<string>? wakes) || wakes.Count == 0)
            {
                return [];
            }

            List<string> drained = [.. wakes];
            wakes.Clear();
            return drained;
        }
    }

    private async Task<string> SpawnParallelTaskAsync(
        SessionId parentSessionId,
        string groupId,
        ParallelTaskSpec task,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        IReadOnlyList<string>? copiedRefs = task.ArtifactRefs is { Count: > 0 }
            ? [.. task.ArtifactRefs]
            : null;

        if (task.Fork)
        {
            ForkSubagentResult forked = await ForkSubagentAsync(parentSessionId, task.Agent, task.Brief, ct)
                .ConfigureAwait(false);
            lock (_gate)
            {
                if (_children.TryGetValue(forked.ChildSessionId, out ChildRecord? record))
                {
                    _children[forked.ChildSessionId] = record with
                    {
                        Agent = task.Agent,
                        Brief = task.Brief,
                        ArtifactRefs = copiedRefs,
                        GroupId = groupId,
                    };
                }
            }

            return forked.ChildSessionId;
        }

        SpawnSubagentRequest spawnRequest = new(task.Agent, task.Brief, copiedRefs, Branch: null);
        SpawnSubagentResult spawned = await SpawnSubagentAsync(parentSessionId, spawnRequest, ct)
            .ConfigureAwait(false);
        lock (_gate)
        {
            if (_children.TryGetValue(spawned.SessionId, out ChildRecord? record))
            {
                _children[spawned.SessionId] = record with { GroupId = groupId };
            }
        }

        return spawned.SessionId;
    }

    private bool AreAwaitedChildrenSatisfied(SessionId parentSessionId, IReadOnlyList<string> childIds)
    {
        if (childIds.Count == 0)
        {
            return true;
        }

        lock (_gate)
        {
            foreach (string childId in childIds)
            {
                if (!_children.TryGetValue(childId, out ChildRecord? child))
                {
                    return false;
                }

                if (child.Completed)
                {
                    continue;
                }

                if (child.GroupId is not null &&
                    _barriers.TryGetValue(child.GroupId, out BarrierRecord? barrier) &&
                    barrier.WakeEmitted)
                {
                    continue;
                }

                return false;
            }

            _pendingWakesByParent.Remove(parentSessionId.Value);
            return true;
        }
    }

    private void RegisterActiveWait(SessionId parentSessionId, IReadOnlyList<string> childIds)
    {
        HashSet<string> waited = _activeWaitsByParent.GetOrAdd(
            parentSessionId.Value,
            static _ => new HashSet<string>(StringComparer.Ordinal));

        lock (waited)
        {
            foreach (string childId in childIds)
            {
                waited.Add(childId);
            }
        }
    }

    private bool IsChildAwaitedLocked(SessionId parentSessionId, string childId)
    {
        if (!_activeWaitsByParent.TryGetValue(parentSessionId.Value, out HashSet<string>? waited))
        {
            return false;
        }

        lock (waited)
        {
            return waited.Contains(childId);
        }
    }

    private void AddPendingWakeLocked(SessionId parentSessionId, string wakeToken)
    {
        if (!_pendingWakesByParent.TryGetValue(parentSessionId.Value, out HashSet<string>? wakes))
        {
            wakes = new HashSet<string>(StringComparer.Ordinal);
            _pendingWakesByParent[parentSessionId.Value] = wakes;
        }

        wakes.Add(wakeToken);
    }

    private static (bool Triggered, bool EarlyUnreachable, IReadOnlyList<string> CompletedSnapshot)
        RecordBarrierOutcomeLocked(BarrierRecord barrier, string childId, bool succeeded)
    {
        if (succeeded)
        {
            barrier.Succeeded.Add(childId);
        }
        else
        {
            barrier.Failed.Add(childId);
        }

        int succeededCount = barrier.Succeeded.Count;
        int completedCount = succeededCount + barrier.Failed.Count;
        int remainingCount = Math.Max(0, barrier.TotalCount - completedCount);
        bool isAll = string.Equals(barrier.JoinPolicy, "all", StringComparison.Ordinal);

        bool reachedTarget = isAll ? completedCount >= barrier.TotalCount : succeededCount >= barrier.RequiredCount;
        bool unreachable = !isAll && (succeededCount + remainingCount) < barrier.RequiredCount;

        if (barrier.WakeEmitted || (!reachedTarget && !unreachable))
        {
            return (false, false, []);
        }

        barrier.WakeEmitted = true;
        barrier.IsEarlyUnreachableWake = unreachable && !reachedTarget;

        List<string> snapshot = [.. barrier.Succeeded, .. barrier.Failed];
        return (true, barrier.IsEarlyUnreachableWake, snapshot);
    }

    private static (string Policy, int RequiredCount) ValidateJoinPolicy(string joinPolicy, int? quorum, int taskCount)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(joinPolicy);
        string normalized = joinPolicy.Trim().ToLowerInvariant();
        if (string.Equals(normalized, "all", StringComparison.Ordinal))
        {
            return ("all", taskCount);
        }

        if (string.Equals(normalized, "quorum", StringComparison.Ordinal))
        {
            if (!quorum.HasValue)
            {
                throw new ArgumentException("Quorum value is required when joinPolicy is 'quorum'.", nameof(quorum));
            }

            if (quorum.Value < 1 || quorum.Value > taskCount)
            {
                throw new ArgumentOutOfRangeException(nameof(quorum), quorum.Value, "Quorum must be between 1 and the number of tasks.");
            }

            return ("quorum", quorum.Value);
        }

        throw new ArgumentException($"Unsupported join policy '{joinPolicy}'. Expected 'all' or 'quorum'.", nameof(joinPolicy));
    }

    private sealed record ChildRecord(
        string ChildId,
        SessionId ParentSessionId,
        string? RunId,
        string? Agent,
        string? Brief,
        IReadOnlyList<string>? ArtifactRefs,
        string? Branch,
        string? TaskPrompt,
        bool IsFork,
        string? GroupId,
        DateTimeOffset CreatedAtUtc)
    {
        public bool Completed { get; private set; }
        public bool Succeeded { get; private set; }
        public string? Summary { get; private set; }
        public DateTimeOffset? CompletedAtUtc { get; private set; }

        public void MarkCompleted(bool succeeded, string? summary, DateTimeOffset completedAtUtc)
        {
            Completed = true;
            Succeeded = succeeded;
            Summary = summary;
            CompletedAtUtc = completedAtUtc;
        }
    }

    private sealed class BarrierRecord(
        string groupId,
        SessionId parentSessionId,
        string joinPolicy,
        int requiredCount,
        int totalCount)
    {
        public string GroupId { get; } = groupId;
        public SessionId ParentSessionId { get; } = parentSessionId;
        public string JoinPolicy { get; } = joinPolicy;
        public int RequiredCount { get; } = requiredCount;
        public int TotalCount { get; } = totalCount;
        public List<string> ChildIds { get; } = [];
        public HashSet<string> Succeeded { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Failed { get; } = new(StringComparer.Ordinal);
        public bool WakeEmitted { get; set; }
        public bool IsEarlyUnreachableWake { get; set; }
    }
}
