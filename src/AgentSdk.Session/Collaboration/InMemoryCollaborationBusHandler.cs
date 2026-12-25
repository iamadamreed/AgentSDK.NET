using System.Collections.Concurrent;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Mcp;

namespace AgentSdk.Session.Collaboration;

/// <summary>
/// Broker-free in-memory <see cref="ICollaborationBusHandler"/> preserving all message,
/// urgency, and status broadcast fields for Ring 1 local execution.
/// </summary>
public sealed class InMemoryCollaborationBusHandler : ICollaborationBusHandler
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Queue<StoredMessage>> _urgentInboxes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<StoredMessage>> _normalInboxes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StoredStatus> _statuses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _pendingWakes = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;
    private readonly int _maxHops;
    private readonly Action<SessionId, string, string, int?, DateTimeOffset>? _onStatusBroadcast;

    /// <summary>
    /// Initializes a new instance of <see cref="InMemoryCollaborationBusHandler"/>.
    /// </summary>
    /// <param name="timeProvider">Optional clock abstraction; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="maxHops">Maximum hop budget reported for routed messages (must be positive).</param>
    /// <param name="onStatusBroadcast">Optional callback invoked whenever a status snapshot is broadcast.</param>
    public InMemoryCollaborationBusHandler(
        TimeProvider? timeProvider = null,
        int maxHops = 6,
        Action<SessionId, string, string, int?, DateTimeOffset>? onStatusBroadcast = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHops);

        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxHops = maxHops;
        _onStatusBroadcast = onStatusBroadcast;
    }

    /// <inheritdoc />
    public Task<CollaborationMessageResult> SendMessageAsync(
        SessionId fromSession,
        string recipient,
        string content,
        bool urgent,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recipient);
        ArgumentNullException.ThrowIfNull(content);
        ct.ThrowIfCancellationRequested();

        DateTimeOffset sentAt = _timeProvider.GetUtcNow();
        string messageId = string.Concat("msg-", Guid.NewGuid().ToString("N"));
        const int hopCount = 1;
        int hopRemaining = Math.Max(0, _maxHops - hopCount);

        InboxMessageItem item = new(messageId, fromSession.Value, sentAt, hopCount, content);
        StoredMessage stored = new(item, recipient, urgent);

        lock (_gate)
        {
            Dictionary<string, Queue<StoredMessage>> targetMap = urgent ? _urgentInboxes : _normalInboxes;
            if (!targetMap.TryGetValue(recipient, out Queue<StoredMessage>? queue))
            {
                queue = new Queue<StoredMessage>();
                targetMap[recipient] = queue;
            }

            queue.Enqueue(stored);
        }

        _pendingWakes.AddOrUpdate(recipient, 1, static (_, existing) => existing + 1);
        return Task.FromResult(new CollaborationMessageResult("delivered", messageId, hopRemaining));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<InboxMessageItem>> ReadInboxAsync(
        SessionId sessionId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        List<InboxMessageItem> drained = [];
        lock (_gate)
        {
            DrainQueue(_urgentInboxes, sessionId.Value, drained);
            DrainQueue(_normalInboxes, sessionId.Value, drained);
        }

        _pendingWakes.TryRemove(sessionId.Value, out _);
        return Task.FromResult<IReadOnlyList<InboxMessageItem>>(drained);
    }

    /// <inheritdoc />
    public Task<BroadcastStatusResult> BroadcastStatusAsync(
        SessionId sessionId,
        string status,
        string summary,
        int? progressPct = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        ArgumentNullException.ThrowIfNull(summary);
        ct.ThrowIfCancellationRequested();

        if (progressPct is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(progressPct), progressPct, "Progress percentage must be between 0 and 100.");
        }

        DateTimeOffset publishedAt = _timeProvider.GetUtcNow();
        _statuses[sessionId.Value] = new StoredStatus(status, summary, progressPct, publishedAt);
        _onStatusBroadcast?.Invoke(sessionId, status, summary, progressPct, publishedAt);

        return Task.FromResult(new BroadcastStatusResult(status, publishedAt));
    }

    /// <summary>
    /// Returns a non-destructive snapshot of queued messages and their urgency flags for <paramref name="sessionId"/>.
    /// </summary>
    /// <param name="sessionId">Recipient session identifier.</param>
    /// <returns>Queued inbox items ordered with urgent messages ahead of normal messages.</returns>
    public IReadOnlyList<(InboxMessageItem Message, bool Urgent)> PeekInbox(SessionId sessionId)
    {
        List<(InboxMessageItem, bool)> snapshot = [];
        lock (_gate)
        {
            AppendQueue(_urgentInboxes, sessionId.Value, snapshot);
            AppendQueue(_normalInboxes, sessionId.Value, snapshot);
        }

        return snapshot;
    }

    /// <summary>
    /// Attempts to read the latest status broadcast published by <paramref name="sessionId"/>.
    /// </summary>
    /// <param name="sessionId">Publishing session identifier.</param>
    /// <param name="status">Published status token.</param>
    /// <param name="summary">Published human-readable summary.</param>
    /// <param name="progressPct">Published completion percentage, if provided.</param>
    /// <param name="publishedAtUtc">UTC timestamp of publication.</param>
    /// <returns><see langword="true"/> if a status snapshot exists; otherwise <see langword="false"/>.</returns>
    public bool TryGetLatestStatus(
        SessionId sessionId,
        out string status,
        out string summary,
        out int? progressPct,
        out DateTimeOffset publishedAtUtc)
    {
        if (_statuses.TryGetValue(sessionId.Value, out StoredStatus? stored))
        {
            status = stored.Status;
            summary = stored.Summary;
            progressPct = stored.ProgressPct;
            publishedAtUtc = stored.PublishedAtUtc;
            return true;
        }

        status = string.Empty;
        summary = string.Empty;
        progressPct = null;
        publishedAtUtc = default;
        return false;
    }

    /// <summary>
    /// Returns the number of unread wake triggers coalesced for <paramref name="sessionId"/> since its last inbox drain.
    /// </summary>
    /// <param name="sessionId">Target session identifier.</param>
    /// <returns>Pending wake count.</returns>
    public int GetPendingWakeCount(SessionId sessionId) =>
        _pendingWakes.TryGetValue(sessionId.Value, out int count) ? count : 0;

    private static void DrainQueue(
        Dictionary<string, Queue<StoredMessage>> map,
        string sessionKey,
        List<InboxMessageItem> target)
    {
        if (!map.TryGetValue(sessionKey, out Queue<StoredMessage>? queue))
        {
            return;
        }

        while (queue.Count > 0)
        {
            target.Add(queue.Dequeue().Item);
        }

        map.Remove(sessionKey);
    }

    private static void AppendQueue(
        Dictionary<string, Queue<StoredMessage>> map,
        string sessionKey,
        List<(InboxMessageItem, bool)> target)
    {
        if (!map.TryGetValue(sessionKey, out Queue<StoredMessage>? queue))
        {
            return;
        }

        foreach (StoredMessage stored in queue)
        {
            target.Add((stored.Item, stored.Urgent));
        }
    }

    private sealed record StoredMessage(InboxMessageItem Item, string Recipient, bool Urgent);

    private sealed record StoredStatus(string Status, string Summary, int? ProgressPct, DateTimeOffset PublishedAtUtc);
}
