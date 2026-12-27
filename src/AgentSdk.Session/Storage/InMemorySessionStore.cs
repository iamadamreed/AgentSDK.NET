using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;

namespace AgentSdk.Session.Storage;

/// <summary>
/// In-memory thread-safe implementation of <see cref="ISessionJournal"/> and <see cref="ISessionRegistry"/>
/// with optimistic CAS sequence enforcement and replay-to-live streaming.
/// </summary>
/// <remarks>
/// <see cref="WatchAsync"/> subscribes to the live broadcast list and snapshots existing durable
/// events atomically under <c>SessionLog._gate</c> before yielding any replayed events, then
/// deduplicates durable events using the <c>lastDurableSeq</c> high-water mark so no live event is
/// missed or duplicated across the snapshot-to-live handoff. Volatile live-only events use
/// <c>Sequence == 0</c> and bounded <see cref="BoundedChannelFullMode.DropOldest"/> delivery so
/// slow watchers cannot stall writers.
/// </remarks>
public sealed class InMemorySessionStore : ISessionJournal, ISessionRegistry
{
    private const int WatcherChannelCapacity = 256;

    private readonly ConcurrentDictionary<string, SessionLog> _logs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SessionSnapshot> _snapshots = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public Task<AgentEvent> AppendAsync(
        AgentEvent evt,
        ulong? expectedLastSequence = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(evt);
        ct.ThrowIfCancellationRequested();

        SessionLog log = _logs.GetOrAdd(evt.SessionId.Value, static _ => new SessionLog());
        AgentEvent stored = log.Append(evt, expectedLastSequence);
        return Task.FromResult(stored);
    }

    /// <summary>
    /// Publishes a volatile live-only event (<c>Sequence == 0</c>) to active watchers without storing it durably.
    /// </summary>
    /// <param name="evt">The volatile event to broadcast.</param>
    public void PublishLive(AgentEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (_logs.TryGetValue(evt.SessionId.Value, out SessionLog? log))
        {
            AgentEvent volatileEvt = evt.Sequence == 0 ? evt : evt with { Sequence = 0 };
            log.BroadcastLive(volatileEvt);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<AgentEvent>> ReadRangeAsync(
        SessionId sessionId,
        ulong afterSequence = 0,
        int maxCount = 1000,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (maxCount <= 0 || !_logs.TryGetValue(sessionId.Value, out SessionLog? log))
        {
            return Task.FromResult<IReadOnlyList<AgentEvent>>([]);
        }

        IReadOnlyList<AgentEvent> events = log.ReadRange(afterSequence, maxCount);
        return Task.FromResult(events);
    }

    /// <inheritdoc />
    public Task<ulong> GetLastSequenceAsync(SessionId sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ulong lastSeq = _logs.TryGetValue(sessionId.Value, out SessionLog? log)
            ? log.GetLastSequence()
            : 0;
        return Task.FromResult(lastSeq);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentEvent> WatchAsync(
        SessionId sessionId,
        ulong afterSequence = 0,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        SessionLog log = _logs.GetOrAdd(sessionId.Value, static _ => new SessionLog());
        Channel<AgentEvent> liveChannel = Channel.CreateBounded<AgentEvent>(new BoundedChannelOptions(WatcherChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false,
        });

        // Subscribe before reading the replay snapshot under _gate so zero live events are missed
        // in the gap between replay and tailing; lastDurableSeq deduplicates any overlap below.
        AgentEvent[] replay = log.SubscribeAndSnapshot(afterSequence, liveChannel.Writer);
        ulong lastDurableSeq = afterSequence;

        try
        {
            foreach (AgentEvent evt in replay)
            {
                ct.ThrowIfCancellationRequested();
                if (evt.Sequence > lastDurableSeq)
                {
                    lastDurableSeq = evt.Sequence;
                }

                yield return evt;
            }

            await foreach (AgentEvent liveEvent in liveChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (liveEvent.Sequence > 0)
                {
                    if (liveEvent.Sequence <= lastDurableSeq)
                    {
                        continue;
                    }

                    lastDurableSeq = liveEvent.Sequence;
                }

                yield return liveEvent;
            }
        }
        finally
        {
            log.Unsubscribe(liveChannel.Writer);
        }
    }

    /// <inheritdoc />
    public Task SaveAsync(SessionSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ct.ThrowIfCancellationRequested();
        _snapshots[snapshot.SessionId.Value] = snapshot;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<SessionSnapshot?> GetAsync(SessionId sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _snapshots.TryGetValue(sessionId.Value, out SessionSnapshot? snapshot);
        return Task.FromResult(snapshot);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SessionSummary>> ListAsync(
        SessionFilter? filter = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        List<SessionSummary> results = [];
        foreach (SessionSnapshot snapshot in _snapshots.Values)
        {
            if (filter is not null)
            {
                if (filter.RunId.HasValue && snapshot.RunId != filter.RunId)
                {
                    continue;
                }

                if (filter.Provider.HasValue && snapshot.Provider != filter.Provider.Value)
                {
                    continue;
                }

                if (filter.State.HasValue && snapshot.State != filter.State.Value)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(filter.AgentSlug)
                    && !string.Equals(snapshot.AgentSlug, filter.AgentSlug, StringComparison.Ordinal))
                {
                    continue;
                }
            }

            results.Add(new SessionSummary
            {
                SessionId = snapshot.SessionId,
                Provider = snapshot.Provider,
                AgentSlug = snapshot.AgentSlug,
                State = snapshot.State,
                LastSequence = snapshot.LastSequence,
                CompletedTurns = snapshot.CompletedTurns,
                TotalSpentUsd = snapshot.TotalSpentUsd,
                UpdatedAtUtc = snapshot.UpdatedAtUtc,
            });
        }

        results.Sort(static (a, b) =>
        {
            int timeCmp = b.UpdatedAtUtc.CompareTo(a.UpdatedAtUtc);
            return timeCmp != 0
                ? timeCmp
                : string.CompareOrdinal(a.SessionId.Value, b.SessionId.Value);
        });

        return Task.FromResult<IReadOnlyList<SessionSummary>>(results);
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(SessionId sessionId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        bool removed = _snapshots.TryRemove(sessionId.Value, out _);
        return Task.FromResult(removed);
    }

    private sealed class SessionLog
    {
        private readonly Lock _gate = new();
        private readonly List<AgentEvent> _events = [];
        private readonly List<ChannelWriter<AgentEvent>> _subscribers = [];

        public AgentEvent Append(AgentEvent evt, ulong? expectedLastSequence)
        {
            using (_gate.EnterScope())
            {
                ulong currentLast = (ulong)_events.Count;
                if (expectedLastSequence.HasValue && currentLast != expectedLastSequence.Value)
                {
                    throw new SessionConflictException(
                        evt.SessionId,
                        $"Expected last sequence {expectedLastSequence.Value}, but journal head is {currentLast}.");
                }

                ulong nextSequence = currentLast + 1;
                AgentEvent stored = evt.Sequence == nextSequence ? evt : evt with { Sequence = nextSequence };
                _events.Add(stored);

                for (int i = _subscribers.Count - 1; i >= 0; i--)
                {
                    _ = _subscribers[i].TryWrite(stored);
                }

                return stored;
            }
        }

        public void BroadcastLive(AgentEvent evt)
        {
            using (_gate.EnterScope())
            {
                for (int i = _subscribers.Count - 1; i >= 0; i--)
                {
                    _ = _subscribers[i].TryWrite(evt);
                }
            }
        }

        public ulong GetLastSequence()
        {
            using (_gate.EnterScope())
            {
                return (ulong)_events.Count;
            }
        }

        public AgentEvent[] ReadRange(ulong afterSequence, int maxCount)
        {
            using (_gate.EnterScope())
            {
                if (afterSequence >= (ulong)_events.Count)
                {
                    return [];
                }

                int startIndex = (int)afterSequence;
                int count = Math.Min(maxCount, _events.Count - startIndex);
                AgentEvent[] slice = new AgentEvent[count];
                CollectionsMarshal.AsSpan(_events).Slice(startIndex, count).CopyTo(slice);
                return slice;
            }
        }

        public AgentEvent[] SubscribeAndSnapshot(ulong afterSequence, ChannelWriter<AgentEvent> writer)
        {
            using (_gate.EnterScope())
            {
                _subscribers.Add(writer);
                if (afterSequence >= (ulong)_events.Count)
                {
                    return [];
                }

                int startIndex = (int)afterSequence;
                int count = _events.Count - startIndex;
                AgentEvent[] snapshot = new AgentEvent[count];
                CollectionsMarshal.AsSpan(_events).Slice(startIndex, count).CopyTo(snapshot);
                return snapshot;
            }
        }

        public void Unsubscribe(ChannelWriter<AgentEvent> writer)
        {
            using (_gate.EnterScope())
            {
                _subscribers.Remove(writer);
            }
        }
    }
}
