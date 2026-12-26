using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Extensions.AI;
using AgentSdk.Testing;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.AI;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class ChatClientStreamingBenchmarks : IAsyncDisposable
{
    private static readonly SessionId BenchSessionId = new("sess-chat-bench");

    private ChatMessage[] _singlePrompt = [];
    private AgentEvent[] _singleItemScript = [];
    private AgentEvent[] _multiItemScript = [];
    private FakeAgentClient _fakeClient = null!;
    private IChatClient _chatClient = null!;

    [Params(16, 128)]
    public int DeltaCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _singlePrompt = [new ChatMessage(ChatRole.User, "Summarize the diff.")];
        _fakeClient = new FakeAgentClient();
        _chatClient = _fakeClient.AsIChatClient(() => new AgentSessionOptions
        {
            WorkingDirectory = "/tmp/bench",
            SystemPromptOverride = "You are concise.",
        });

        _singleItemScript = BuildScript(DeltaCount, distinctItems: false);
        _multiItemScript = BuildScript(DeltaCount, distinctItems: true);
    }

    [GlobalCleanup]
    public async ValueTask DisposeAsync()
    {
        _chatClient?.Dispose();
        if (_fakeClient is not null)
        {
            await _fakeClient.DisposeAsync().ConfigureAwait(false);
        }

        GC.SuppressFinalize(this);
    }

    [Benchmark(Baseline = true)]
    public async Task<int> StreamSingleItemIdAsync()
    {
        _fakeClient.EnqueueStreamEvents(_singleItemScript);
        int count = 0;
        await foreach (ChatResponseUpdate _ in _chatClient.GetStreamingResponseAsync(_singlePrompt).ConfigureAwait(false))
        {
            count++;
        }

        return count;
    }

    [Benchmark]
    public async Task<int> StreamMultiItemIdsAsync()
    {
        _fakeClient.EnqueueStreamEvents(_multiItemScript);
        int count = 0;
        await foreach (ChatResponseUpdate _ in _chatClient.GetStreamingResponseAsync(_singlePrompt).ConfigureAwait(false))
        {
            count++;
        }

        return count;
    }

    private static AgentEvent[] BuildScript(int deltaCount, bool distinctItems)
    {
        AgentEvent[] events = new AgentEvent[deltaCount + 2];
        for (int i = 0; i < deltaCount; i++)
        {
            string itemId = distinctItems ? $"item-{i % 4}" : "item-0";
            events[i] = SessionTestFixtures.CreateContentDelta(BenchSessionId, itemId, "tok ", (ulong)i, $"e-{i}");
        }

        events[deltaCount] = new TranscriptItemEvent
        {
            SessionId = BenchSessionId,
            Sequence = 1,
            JournalEpoch = "j1",
            ItemId = "item-0",
            Kind = "assistant_text",
            IsCompleted = true,
            Text = "tok ",
            EventId = "e-item",
            SourceTimestampUtc = SessionTestFixtures.DefaultTimestampUtc,
            PublishedAtUtc = SessionTestFixtures.DefaultTimestampUtc,
        };
        events[deltaCount + 1] = SessionTestFixtures.CreateTurnCompleted(BenchSessionId, sequence: 2, eventId: "e-done");
        return events;
    }
}
