using System.Runtime.CompilerServices;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Extensions.AI;
using AgentSdk.Extensions.DependencyInjection;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Nats.DependencyInjection;
using AgentSdk.Worker;
using Microsoft.Extensions.AI;

namespace AgentSdk.AotSmoke;

internal static class ExtensionsAndHarnessSmokeScenarios
{
    public static async Task VerifyExtensionsAiAndDiAotSmokeAsync(SessionId sessionId, DateTimeOffset timestamp)
    {
        AotServiceCollection services = [];
        services.AddAgentSdk(opts => opts.RegisterLocalProcessHost = false);
        services.AddHarnessDriver<ClaudeHarnessDriver>();
        services.AddHarnessDriver<AntigravityHarnessDriver>();
        services.AddHarnessDriver<GrokHarnessDriver>();

        if (services.All(static sd => sd.ServiceType != typeof(IAgentClient)))
        {
            throw new InvalidOperationException("AddAgentSdk did not register IAgentClient.");
        }

        StubAgentClient client = new(sessionId, timestamp);
        await using (client.ConfigureAwait(false))
        {
            using IChatClient chatClient = client.AsIChatClient("/tmp/aot-smoke", provider: AgentProviderId.Claude);
            ChatResponse response = await chatClient.GetResponseAsync([new ChatMessage(ChatRole.User, "ping")]).ConfigureAwait(false);
            if (!string.Equals(response.Text, "pong", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"AgentClientChatClient.GetResponseAsync returned unexpected text: {response.Text}");
            }

            int streamUpdates = 0;
            await foreach (ChatResponseUpdate _ in chatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "stream")]).ConfigureAwait(false))
            {
                streamUpdates++;
            }

            if (streamUpdates != 2)
            {
                throw new InvalidOperationException($"AgentClientChatClient.GetStreamingResponseAsync returned {streamUpdates} updates; expected 2.");
            }
        }
    }

    public static void VerifyWorkerAndHarnessDriversAotSmoke(SessionId sessionId)
    {
        AotServiceCollection workerServices = [];
        workerServices.AddAgentNats(opts => opts.SubjectPrefix = "aot-worker");
        workerServices.AddAgentSdk(opts => opts.RegisterLocalProcessHost = false);
        workerServices.AddAgentWorker(opts =>
        {
            opts.WorkerId = new WorkerId("worker-aot");
            opts.EnableSessionRpcServer = false;
            opts.EnableWorkQueueConsumer = false;
        });

        if (workerServices.All(static sd => sd.ServiceType != typeof(AgentWorkerOptions)))
        {
            throw new InvalidOperationException("AddAgentWorker did not register AgentWorkerOptions.");
        }

        HarnessStartSpec spec = new()
        {
            SessionId = sessionId,
            VendorSessionId = "vendor-aot",
            Mode = StartMode.New,
            AgentEpoch = 1,
            WorkingDirectory = Path.GetTempPath(),
            ConfigDirectory = Path.GetTempPath(),
            TempDirectory = Path.GetTempPath(),
            SystemPromptSnapshot = "aot smoke",
        };

        VerifyDriverPlan(new ClaudeHarnessDriver("/bin/echo"), spec, AgentProviderId.Claude);
        VerifyDriverPlan(new AntigravityHarnessDriver("/bin/echo"), spec, AgentProviderId.Antigravity);
        VerifyDriverPlan(new GrokHarnessDriver("/bin/echo"), spec, AgentProviderId.Grok);
    }

    private static void VerifyDriverPlan(IHarnessDriver driver, HarnessStartSpec spec, AgentProviderId expectedProvider)
    {
        if (driver.ProviderId != expectedProvider)
        {
            throw new InvalidOperationException($"Unexpected driver provider: {driver.ProviderId} (expected {expectedProvider}).");
        }

        AgentLaunchPlan plan = driver.PlanLaunch(spec);
        if (string.IsNullOrWhiteSpace(plan.ExecutablePath))
        {
            throw new InvalidOperationException($"Driver {expectedProvider} produced an empty ExecutablePath.");
        }
    }

    private sealed class StubAgentClient(SessionId sessionId, DateTimeOffset timestamp) : IAgentClient
    {
        public Task<IAgentSession> CreateSessionAsync(AgentSessionOptions options, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IAgentSession> AttachSessionAsync(SessionId id, SessionAttachOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IAgentSession> ForkSessionAsync(SessionId sourceSessionId, SessionForkOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct = default)
        {
            TurnResult turn = new()
            {
                SessionId = sessionId,
                TurnId = "turn-aot",
                SendKey = "send-aot",
                Outcome = TurnOutcome.Success,
                ResponseText = "pong",
                Usage = new TurnUsage { InputTokens = 5, OutputTokens = 2 },
            };
            SessionSnapshot snapshot = new()
            {
                SessionId = sessionId,
                Provider = AgentProviderId.Claude,
                UpdatedAtUtc = timestamp,
            };
            return Task.FromResult(new AgentRunResult(turn, snapshot));
        }

        public async IAsyncEnumerable<AgentEvent> StreamRunAsync(
            AgentRunRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield return new ContentDeltaEvent
            {
                SessionId = sessionId,
                Sequence = 1,
                JournalEpoch = "j1",
                ItemId = "item-1",
                ByteOffset = 0,
                DeltaText = "pong",
                EventId = "evt-1",
                SourceTimestampUtc = timestamp,
                PublishedAtUtc = timestamp,
            };
            yield return new TurnEvent
            {
                SessionId = sessionId,
                Sequence = 2,
                JournalEpoch = "j1",
                TurnId = "turn-aot",
                IsCompleted = true,
                Outcome = TurnOutcome.Success,
                EventId = "evt-2",
                SourceTimestampUtc = timestamp,
                PublishedAtUtc = timestamp,
            };
        }

        public Task<IReadOnlyList<SessionSummary>> ListSessionsAsync(SessionFilter? filter = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SessionSummary>>([]);

        public Task<IReadOnlyList<WorkerNodeInfo>> ListWorkersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<WorkerNodeInfo>>([]);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
