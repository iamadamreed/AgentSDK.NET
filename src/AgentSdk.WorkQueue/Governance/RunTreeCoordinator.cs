using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.WorkQueue.Governance;

/// <summary>
/// Thread-safe in-memory <see cref="IRunTreeCoordinator"/> maintaining linked
/// <see cref="CancellationTokenSource"/> instances across parent-child session trees.
/// </summary>
/// <remarks>
/// Child sessions inherit cancellation from their parent via linked tokens.
/// <see cref="CancelSubtree"/> snapshots targets under lock and invokes <c>Cancel()</c> outside
/// the lock to prevent deadlocks if cancellation callbacks re-enter the coordinator.
/// </remarks>
public sealed class RunTreeCoordinator : IRunTreeCoordinator, IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<SessionId, SessionNode> _nodes = [];
    private readonly Dictionary<SessionId, HashSet<SessionId>> _children = [];
    private readonly Dictionary<SessionId, SessionId> _parents = [];
    private bool _disposed;

    /// <inheritdoc />
    public CancellationToken RegisterSession(
        SessionId sessionId,
        SessionId? parentSessionId = null,
        CancellationToken externalCancellation = default)
    {
        if (parentSessionId == sessionId)
        {
            throw new ArgumentException("A session cannot be its own parent.", nameof(parentSessionId));
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_nodes.ContainsKey(sessionId))
            {
                throw new InvalidOperationException($"Session '{sessionId}' is already registered.");
            }

            CancellationTokenSource cts;
            if (parentSessionId is { } parentId)
            {
                if (_nodes.TryGetValue(parentId, out SessionNode? parentNode))
                {
                    cts = externalCancellation.CanBeCanceled
                        ? CancellationTokenSource.CreateLinkedTokenSource(parentNode.Cts.Token, externalCancellation)
                        : CancellationTokenSource.CreateLinkedTokenSource(parentNode.Cts.Token);
                }
                else
                {
                    cts = externalCancellation.CanBeCanceled
                        ? CancellationTokenSource.CreateLinkedTokenSource(externalCancellation)
                        : new CancellationTokenSource();
                }

                if (!_children.TryGetValue(parentId, out HashSet<SessionId>? childSet))
                {
                    childSet = [];
                    _children[parentId] = childSet;
                }

                childSet.Add(sessionId);
                _parents[sessionId] = parentId;
            }
            else
            {
                cts = externalCancellation.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(externalCancellation)
                    : new CancellationTokenSource();
            }

            _nodes[sessionId] = new SessionNode(cts);
            return cts.Token;
        }
    }

    /// <inheritdoc />
    public CancellationToken? GetToken(SessionId sessionId)
    {
        lock (_gate)
        {
            return _nodes.TryGetValue(sessionId, out SessionNode? node) ? node.Cts.Token : null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<SessionId> GetChildren(SessionId parentSessionId)
    {
        lock (_gate)
        {
            if (!_children.TryGetValue(parentSessionId, out HashSet<SessionId>? childSet) || childSet.Count == 0)
            {
                return [];
            }

            List<SessionId> result = [.. childSet];
            return result;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<SessionId> GetDescendants(SessionId parentSessionId)
    {
        lock (_gate)
        {
            return CollectDescendantsLocked(parentSessionId);
        }
    }

    /// <inheritdoc />
    public int CancelSubtree(SessionId sessionId, string? reason = null)
    {
        List<CancellationTokenSource> toCancel = [];

        lock (_gate)
        {
            if (_disposed)
            {
                return 0;
            }

            List<SessionId> targets = [sessionId, .. CollectDescendantsLocked(sessionId)];
            foreach (SessionId target in targets)
            {
                if (_nodes.TryGetValue(target, out SessionNode? node) && !node.CancelRequested)
                {
                    node.CancelRequested = true;
                    toCancel.Add(node.Cts);
                }
            }
        }

        // Invoke Cancel outside _gate so synchronous cancellation callbacks cannot deadlock on re-entry.
        foreach (CancellationTokenSource cts in toCancel)
        {
            cts.Cancel();
        }

        return toCancel.Count;
    }

    /// <inheritdoc />
    public bool UnregisterSession(SessionId sessionId)
    {
        SessionNode? removed;

        lock (_gate)
        {
            if (!_nodes.Remove(sessionId, out removed))
            {
                return false;
            }

            if (_parents.Remove(sessionId, out SessionId parentId)
                && _children.TryGetValue(parentId, out HashSet<SessionId>? siblings))
            {
                siblings.Remove(sessionId);
                if (siblings.Count == 0)
                {
                    _children.Remove(parentId);
                }
            }
        }

        removed.Cts.Dispose();
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        List<SessionNode> nodesToDispose;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            nodesToDispose = [.. _nodes.Values];
            _nodes.Clear();
            _children.Clear();
            _parents.Clear();
        }

        foreach (SessionNode node in nodesToDispose)
        {
            node.Cts.Dispose();
        }
    }

    private List<SessionId> CollectDescendantsLocked(SessionId rootSessionId)
    {
        List<SessionId> descendants = [];
        Queue<SessionId> queue = new();
        HashSet<SessionId> visited = [rootSessionId];
        queue.Enqueue(rootSessionId);

        while (queue.Count > 0)
        {
            SessionId current = queue.Dequeue();
            if (!_children.TryGetValue(current, out HashSet<SessionId>? childSet))
            {
                continue;
            }

            foreach (SessionId child in childSet)
            {
                if (visited.Add(child))
                {
                    descendants.Add(child);
                    queue.Enqueue(child);
                }
            }
        }

        return descendants;
    }

    private sealed class SessionNode(CancellationTokenSource cts)
    {
        public CancellationTokenSource Cts { get; } = cts;

        public bool CancelRequested { get; set; }
    }
}
