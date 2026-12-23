using System.Text;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Runtime;
using AgentSdk.Session.Storage;
using AgentSdk.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class SessionRuntimeModelBasedTests
{
    [Test]
    public async Task Seeded_Stateful_Operation_Sequence_Preserves_SessionFold_And_Epoch_Invariants()
    {
        const int seed = 20261223;
        Random rng = new(seed);
        string tempRoot = Path.Combine(Path.GetTempPath(), $"agentsdk-mbt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            FakeTimeProvider time = new(SessionTestFixtures.DefaultTimestampUtc);
            InMemorySessionStore store = new();
            SessionId sessionId = new("sess-mbt-1");
            int faultNextLaunch = 0;

            InMemoryHarnessDriver driver = CreateEchoDriver(sessionId, time);
            FaultInjectingProcessHost host = CreateFaultHost(time, () => Interlocked.Exchange(ref faultNextLaunch, 0));
            SessionRuntime runtime = CreateRuntime(tempRoot, sessionId, driver, host, store, time);

            try
            {
                int expectedTurns = await ExecuteOperationSequenceAsync(rng, runtime, time, () => Interlocked.Exchange(ref faultNextLaunch, 1))
                    .ConfigureAwait(false);
                await AssertReplayInvariantAsync(store, sessionId, runtime.CurrentSnapshot, expectedTurns)
                    .ConfigureAwait(false);
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static async Task<int> ExecuteOperationSequenceAsync(
        Random rng,
        SessionRuntime runtime,
        FakeTimeProvider time,
        Action armNextLaunchFault)
    {
        ulong prevSequence = 0;
        ulong prevEpoch = 0;
        int expectedCompletedTurns = 0;

        for (int step = 0; step < 20; step++)
        {
            int op = rng.Next(0, 4);
            time.Advance(TimeSpan.FromSeconds(5));

            if (op is 0 or 1)
            {
                try
                {
                    TurnResult result = await runtime
                        .SendAsync($"Prompt {step}", new SendOptions { IdempotencyKey = $"mbt-key-{step}" })
                        .ConfigureAwait(false);
                    await Assert.That(result.Outcome).IsEqualTo(TurnOutcome.Success);
                    expectedCompletedTurns++;
                }
                catch (IOException)
                {
                    // Expected when a transient launch fault was injected on this step.
                }
            }
            else if (op == 2)
            {
                await runtime.SleepAsync().ConfigureAwait(false);
                await Assert.That(runtime.CurrentSnapshot.State).IsEqualTo(SessionState.AsleepIdle);
            }
            else
            {
                await runtime.InterruptAsync().ConfigureAwait(false);
                if (runtime.CurrentSnapshot.State == SessionState.AsleepIdle)
                {
                    armNextLaunchFault();
                }
            }

            SessionSnapshot snap = runtime.CurrentSnapshot;
            await Assert.That(snap.LastSequence).IsGreaterThanOrEqualTo(prevSequence);
            await Assert.That(snap.AgentEpoch).IsGreaterThanOrEqualTo(prevEpoch);
            await Assert.That(snap.CompletedTurns).IsEqualTo(expectedCompletedTurns);

            prevSequence = snap.LastSequence;
            prevEpoch = snap.AgentEpoch;
        }

        return expectedCompletedTurns;
    }

    private static async Task AssertReplayInvariantAsync(
        InMemorySessionStore store,
        SessionId sessionId,
        SessionSnapshot liveSnapshot,
        int expectedTurns)
    {
        IReadOnlyList<AgentEvent> journal = await store.ReadRangeAsync(sessionId, 0, int.MaxValue).ConfigureAwait(false);
        ulong expectedSeq = 1;
        foreach (AgentEvent evt in journal)
        {
            await Assert.That(evt.Sequence).IsEqualTo(expectedSeq++);
        }

        SessionSnapshot replayed = SessionFold.Replay(
            SessionTestFixtures.CreateSnapshot(sessionId, AgentProviderId.Claude, SessionState.AsleepIdle, SessionTestFixtures.DefaultTimestampUtc, lastSequence: 0),
            journal);
        await Assert.That(replayed.LastSequence).IsEqualTo(liveSnapshot.LastSequence);
        await Assert.That(replayed.CompletedTurns).IsEqualTo(expectedTurns);
        await Assert.That(replayed.State).IsEqualTo(liveSnapshot.State);
    }

    private static FaultInjectingProcessHost CreateFaultHost(FakeTimeProvider time, Func<int> consumeFault)
    {
        FakeProcessHost baseHost = new(
            time,
            defaultScriptFactory: _ => new FakeProcessSessionScript
            {
                ExitAfterInitialOutput = false,
                StdinResponder = static (line, _) =>
                    ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([line]),
            });
        return new FaultInjectingProcessHost(
            baseHost,
            launchFaultFactory: (_, _) => consumeFault() == 1
                ? new IOException("simulated transient spawn failure")
                : null,
            timeProvider: time);
    }

    private static InMemoryHarnessDriver CreateEchoDriver(SessionId sessionId, FakeTimeProvider time)
    {
        int turnCounter = 0;
        InMemoryHarnessDriver driver = new(AgentProviderId.Claude);
        driver.ConnectionOpened = (conn, stdin, _) =>
        {
            conn.SendPromptHandler = async (_, sendKey, ct) =>
            {
                int t = Interlocked.Increment(ref turnCounter);
                await stdin.WriteLineAsync(Encoding.UTF8.GetBytes($"turn:{t}:{sendKey}"), ct).ConfigureAwait(false);
            };
            conn.LineHandler = (lineNo, line, ts, _) => BuildTurnEventsAsync(sessionId, lineNo, line, ts);
        };
        return driver;
    }

    private static ValueTask<IReadOnlyList<AgentEvent>> BuildTurnEventsAsync(
        SessionId sessionId,
        ulong lineNo,
        ReadOnlyMemory<byte> line,
        DateTimeOffset ts)
    {
        string text = Encoding.UTF8.GetString(line.Span);
        if (!text.StartsWith("turn:", StringComparison.Ordinal))
        {
            return ValueTask.FromResult<IReadOnlyList<AgentEvent>>([]);
        }

        string[] parts = text.Split(':', 3);
        string turnId = $"turn-{parts[1]}";
        string sendKey = parts[2];
        AgentEvent[] events =
        [
            new TurnEvent
            {
                SessionId = sessionId,
                JournalEpoch = "j1",
                TurnId = turnId,
                IsCompleted = false,
                PromptKey = sendKey,
                SourceTimestampUtc = ts,
                PublishedAtUtc = ts,
                EventId = $"evt-start-{lineNo}",
            },
            new TranscriptItemEvent
            {
                SessionId = sessionId,
                JournalEpoch = "j1",
                ItemId = $"item-{lineNo}",
                Kind = "assistant_text",
                IsCompleted = true,
                Text = $"reply-{parts[1]}",
                SourceTimestampUtc = ts,
                PublishedAtUtc = ts,
                EventId = $"evt-item-{lineNo}",
            },
            new TurnEvent
            {
                SessionId = sessionId,
                JournalEpoch = "j1",
                TurnId = turnId,
                IsCompleted = true,
                Outcome = TurnOutcome.Success,
                SourceTimestampUtc = ts,
                PublishedAtUtc = ts,
                EventId = $"evt-end-{lineNo}",
            },
        ];
        return ValueTask.FromResult<IReadOnlyList<AgentEvent>>(events);
    }

    private static SessionRuntime CreateRuntime(
        string tempRoot,
        SessionId sessionId,
        InMemoryHarnessDriver driver,
        FaultInjectingProcessHost host,
        InMemorySessionStore store,
        FakeTimeProvider time) => new(new SessionRuntimeOptions
        {
            InitialSnapshot = SessionTestFixtures.CreateSnapshot(sessionId, AgentProviderId.Claude, SessionState.AsleepIdle, time.GetUtcNow(), lastSequence: 0),
            Driver = driver,
            ProcessHost = host,
            Journal = store,
            Registry = store,
            PermissionPolicy = new CompiledToolPermissionPolicy(new ToolPolicySpec(), tempRoot, new ToolPolicyCompiler(), AgentProviderId.Claude),
            WorkingDirectory = tempRoot,
            ConfigDirectory = Path.Combine(tempRoot, "cfg"),
            TempDirectory = Path.Combine(tempRoot, "tmp"),
            SystemPromptSnapshot = "Model-based test prompt.",
            TimeProvider = time,
            SessionStateRootDirectory = tempRoot,
        });
}
