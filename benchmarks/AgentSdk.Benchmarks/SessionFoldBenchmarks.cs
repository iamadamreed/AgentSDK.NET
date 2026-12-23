using System.Globalization;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Session;
using BenchmarkDotNet.Attributes;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class SessionFoldBenchmarks
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    private SessionSnapshot _initialSnapshot = null!;
    private AgentEvent[] _events = [];

    [Params(100, 1000)]
    public int EventCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        SessionId sessionId = new("sess-bench");
        _initialSnapshot = new SessionSnapshot
        {
            SessionId = sessionId,
            Provider = AgentProviderId.Claude,
            State = SessionState.AsleepIdle,
            UpdatedAtUtc = BaseTime,
        };

        Random rng = new(42);
        _events = new AgentEvent[EventCount];
        ulong sequence = 0;
        int turnIndex = 0;

        for (int i = 0; i < EventCount; i++)
        {
            DateTimeOffset ts = BaseTime.AddMilliseconds(i * 10);
            _events[i] = CreateEvent(sessionId, i, rng, ts, ref sequence, ref turnIndex);
        }
    }

    [Benchmark]
    public SessionSnapshot ReplayEvents() => SessionFold.Replay(_initialSnapshot, _events);

    private static AgentEvent CreateEvent(
        SessionId sessionId,
        int index,
        Random rng,
        DateTimeOffset ts,
        ref ulong sequence,
        ref int turnIndex)
    {
        string eventId = string.Create(CultureInfo.InvariantCulture, $"evt-{index}");
        int kind = index % 6;
        if (kind == 0)
        {
            return new ContentDeltaEvent
            {
                SessionId = sessionId,
                Sequence = 0,
                JournalEpoch = "j1",
                ItemId = "item-1",
                ByteOffset = (ulong)index,
                DeltaText = "token",
                EventId = eventId,
                SourceTimestampUtc = ts,
                PublishedAtUtc = ts,
            };
        }

        sequence++;
        return kind switch
        {
            1 => CreateTurnEvent(sessionId, sequence, string.Create(CultureInfo.InvariantCulture, $"turn-{++turnIndex}"), isCompleted: false, eventId, ts),
            2 => CreateUsageEvent(sessionId, sequence, string.Create(CultureInfo.InvariantCulture, $"turn-{turnIndex}"), rng, eventId, ts),
            3 => CreateSendAdmittedEvent(sessionId, sequence, index, eventId, ts),
            4 => CreateInteractionEvent(sessionId, sequence, index, eventId, ts),
            _ => CreateTurnEvent(sessionId, sequence, string.Create(CultureInfo.InvariantCulture, $"turn-{turnIndex}"), isCompleted: true, eventId, ts),
        };
    }

    private static TurnEvent CreateTurnEvent(
        SessionId sessionId,
        ulong sequence,
        string turnId,
        bool isCompleted,
        string eventId,
        DateTimeOffset ts) => new()
        {
            SessionId = sessionId,
            Sequence = sequence,
            JournalEpoch = "j1",
            TurnId = turnId,
            IsCompleted = isCompleted,
            Outcome = isCompleted ? TurnOutcome.Success : TurnOutcome.Unspecified,
            EventId = eventId,
            SourceTimestampUtc = ts,
            PublishedAtUtc = ts,
        };

    private static UsageObservedEvent CreateUsageEvent(
        SessionId sessionId,
        ulong sequence,
        string turnId,
        Random rng,
        string eventId,
        DateTimeOffset ts) => new()
        {
            SessionId = sessionId,
            Sequence = sequence,
            JournalEpoch = "j1",
            TurnId = turnId,
            Model = "claude-sonnet",
            InputTokens = (ulong)rng.Next(100, 2000),
            OutputTokens = (ulong)rng.Next(50, 800),
            CacheReadTokens = (ulong)rng.Next(500, 10_000),
            EstimatedCostUsd = 0.0025m,
            EventId = eventId,
            SourceTimestampUtc = ts,
            PublishedAtUtc = ts,
        };

    private static SendAdmittedEvent CreateSendAdmittedEvent(
        SessionId sessionId,
        ulong sequence,
        int index,
        string eventId,
        DateTimeOffset ts) => new()
        {
            SessionId = sessionId,
            Sequence = sequence,
            JournalEpoch = "j1",
            SendKey = string.Create(CultureInfo.InvariantCulture, $"send-{index}"),
            Verb = "prompt",
            EventId = eventId,
            SourceTimestampUtc = ts,
            PublishedAtUtc = ts,
        };

    private static InteractionRequestedEvent CreateInteractionEvent(
        SessionId sessionId,
        ulong sequence,
        int index,
        string eventId,
        DateTimeOffset ts) => new()
        {
            SessionId = sessionId,
            Sequence = sequence,
            JournalEpoch = "j1",
            InteractionId = string.Create(CultureInfo.InvariantCulture, $"int-{index}"),
            Kind = "approval",
            Title = "Approve step",
            EventId = eventId,
            SourceTimestampUtc = ts,
            PublishedAtUtc = ts,
        };
}
