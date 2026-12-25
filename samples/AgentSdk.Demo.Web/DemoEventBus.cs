using System.Collections.Concurrent;
using System.Threading.Channels;

namespace AgentSdk.Demo.Web;

/// <summary>
/// Thread-safe fan-out event bus backing the <c>/api/events</c> Server-Sent Events stream.
/// </summary>
internal sealed class DemoEventBus(TimeProvider timeProvider)
{
    private readonly ConcurrentDictionary<Guid, Channel<DemoSseEvent>> _subscribers = new();
    private readonly ConcurrentQueue<DemoSseEvent> _recentEvents = new();
    private const int MaxRecentEvents = 80;

    public (Guid SubscriptionId, ChannelReader<DemoSseEvent> Reader) Subscribe()
    {
        Guid id = Guid.NewGuid();
        Channel<DemoSseEvent> channel = Channel.CreateBounded<DemoSseEvent>(
            new BoundedChannelOptions(256)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest,
            });

        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid subscriptionId)
    {
        if (_subscribers.TryRemove(subscriptionId, out Channel<DemoSseEvent>? channel))
        {
            channel.Writer.TryComplete();
        }
    }

    public IReadOnlyList<DemoSseEvent> GetRecentEvents() => [.. _recentEvents];

    public void Publish(DemoSseEvent evt)
    {
        _recentEvents.Enqueue(evt);
        while (_recentEvents.Count > MaxRecentEvents)
        {
            _recentEvents.TryDequeue(out _);
        }

        foreach (Channel<DemoSseEvent> channel in _subscribers.Values)
        {
            channel.Writer.TryWrite(evt);
        }
    }

    public void PublishLog(
        string eventKind,
        string? provider,
        string? sessionId,
        string? runId,
        string payloadJson) =>
        Publish(new DemoSseEvent(
            Type: "event_log",
            TimestampUtc: timeProvider.GetUtcNow(),
            SessionId: sessionId,
            RunId: runId,
            Provider: provider,
            Text: null,
            Session: null,
            Factory: null,
            EventKind: eventKind,
            PayloadJson: payloadJson));
}
