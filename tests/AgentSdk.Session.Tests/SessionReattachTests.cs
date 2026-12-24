using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Mcp;
using AgentSdk.Session.Storage;
using AgentSdk.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class SessionReattachTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly ProcessIdentity SampleIdentity = new(4242, BaseTime.UtcTicks, HolderProcessId: 9001);
    private static readonly ProcessIdentity SecondIdentity = new(5353, BaseTime.AddMinutes(1).UtcTicks, HolderProcessId: 9002);

    [Test]
    public async Task SessionFold_Spawned_Populates_ActiveProcess_And_Ready_Or_Reattached_Reset_Failures()
    {
        SessionId sid = new("sess-fold-proc");
        SessionSnapshot state = CreateBaseSnapshot(sid) with { ConsecutiveProcessFailures = 3 };

        state = SessionFold.Apply(state, CreateProcessEvent(sid, 1, "spawned", SampleIdentity));
        await Assert.That(state.ActiveProcess).IsEqualTo(SampleIdentity);
        await Assert.That(state.ConsecutiveProcessFailures).IsEqualTo(3);

        state = SessionFold.Apply(state, CreateProcessEvent(sid, 2, "ready", SampleIdentity));
        await Assert.That(state.ActiveProcess).IsEqualTo(SampleIdentity);
        await Assert.That(state.ConsecutiveProcessFailures).IsEqualTo(0);

        state = SessionFold.Apply(state, CreateExitEvent(sid, 3, ProcessExitReason.Crash));
        await Assert.That(state.ActiveProcess).IsNull();
        await Assert.That(state.ConsecutiveProcessFailures).IsEqualTo(1);

        state = SessionFold.Apply(state, CreateProcessEvent(sid, 4, "reattached", SecondIdentity));
        await Assert.That(state.ActiveProcess).IsEqualTo(SecondIdentity);
        await Assert.That(state.ConsecutiveProcessFailures).IsEqualTo(0);
    }

    [Test]
    [Arguments(ProcessExitReason.NonZeroExit)]
    [Arguments(ProcessExitReason.Crash)]
    [Arguments(ProcessExitReason.Oom)]
    [Arguments(ProcessExitReason.WatchdogKilled)]
    [Arguments(ProcessExitReason.LeaseExpired)]
    [Arguments(ProcessExitReason.HolderLost)]
    [Arguments(ProcessExitReason.MemoryLimitExceeded)]
    [Arguments(ProcessExitReason.OutputLimitExceeded)]
    public async Task SessionFold_Exited_Failure_Reason_Clears_ActiveProcess_And_Increments_Failures(
        ProcessExitReason reason)
    {
        SessionId sid = new("sess-fold-exit-fail");
        SessionSnapshot state = CreateBaseSnapshot(sid) with
        {
            ActiveProcess = SampleIdentity,
            ConsecutiveProcessFailures = 2,
        };

        SessionSnapshot next = SessionFold.Apply(state, CreateExitEvent(sid, 1, reason));

        await Assert.That(next.ActiveProcess).IsNull();
        await Assert.That(next.ConsecutiveProcessFailures).IsEqualTo(3);
    }

    [Test]
    [Arguments(ProcessExitReason.Normal)]
    [Arguments(ProcessExitReason.Signaled)]
    public async Task SessionFold_Exited_Clean_Reason_Clears_ActiveProcess_And_Resets_Failures(
        ProcessExitReason reason)
    {
        SessionId sid = new("sess-fold-exit-clean");
        SessionSnapshot state = CreateBaseSnapshot(sid) with
        {
            ActiveProcess = SampleIdentity,
            ConsecutiveProcessFailures = 4,
        };

        SessionSnapshot next = SessionFold.Apply(state, CreateExitEvent(sid, 1, reason));

        await Assert.That(next.ActiveProcess).IsNull();
        await Assert.That(next.ConsecutiveProcessFailures).IsEqualTo(0);
    }

    [Test]
    public async Task SessionFold_LastProcessedSourceLine_Advances_Within_Epoch_And_Resets_On_New_Epoch()
    {
        SessionId sid = new("sess-fold-line");
        SessionSnapshot state = CreateBaseSnapshot(sid);

        state = SessionFold.Apply(state, CreateNoticeEvent(sid, sequence: 1, agentEpoch: 1, sourceLine: 10));
        await Assert.That(state.AgentEpoch).IsEqualTo(1UL);
        await Assert.That(state.LastProcessedSourceLine).IsEqualTo(10UL);

        state = SessionFold.Apply(state, CreateNoticeEvent(sid, sequence: 2, agentEpoch: 1, sourceLine: 5));
        await Assert.That(state.LastProcessedSourceLine).IsEqualTo(10UL);

        state = SessionFold.Apply(state, CreateNoticeEvent(sid, sequence: 3, agentEpoch: 1, sourceLine: 18));
        await Assert.That(state.LastProcessedSourceLine).IsEqualTo(18UL);

        state = SessionFold.Apply(state, CreateNoticeEvent(sid, sequence: 4, agentEpoch: 2, sourceLine: 3));
        await Assert.That(state.AgentEpoch).IsEqualTo(2UL);
        await Assert.That(state.LastProcessedSourceLine).IsEqualTo(3UL);

        state = SessionFold.Apply(state, CreateNoticeEvent(sid, sequence: 5, agentEpoch: 3, sourceLine: 0));
        await Assert.That(state.AgentEpoch).IsEqualTo(3UL);
        await Assert.That(state.LastProcessedSourceLine).IsEqualTo(0UL);
    }

    [Test]
    [NotInParallel("ProcessReattachMetric")]
    public async Task DirectAgentClient_AttachSessionAsync_Reattaches_Without_Launching_And_Records_Succeeded_Metric()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            SessionId sid = new("sess-reattach-hit");
            await SeedActiveProcessSessionAsync(store, sid, agentEpoch: 2, lastSourceLine: 12, SampleIdentity, "vendor-hit")
                .ConfigureAwait(false);

            FakeReattachableProcessHost processHost = new(time);
            FakeSupervisedProcessHandle supervised = new(
                new ScriptedProcessHandle((int)SampleIdentity.ProcessId, new FakeProcessSessionScript { ExitAfterInitialOutput = false }, time),
                SampleIdentity,
                BaseTime.AddMinutes(10));
            processHost.RegisterSupervisedHandle(sid, agentEpoch: 2, supervised);

            InMemoryHarnessDriver driver = CreateEchoDriver(sid);
            ConcurrentQueue<string?> outcomes = new();
            using MeterListener listener = CreateReattachMetricListener(outcomes);
            WorkerMcpServer mcpServer = new();
            await using (mcpServer.ConfigureAwait(false))
            {
                DirectAgentClient client = CreateClient(tempRoot, mcpServer, store, processHost, driver, time);
                await using (client.ConfigureAwait(false))
                {
                    IAgentSession attached = await client.AttachSessionAsync(sid).ConfigureAwait(false);
                    await AssertReattachSucceededAsync(store, sid, processHost, driver, attached, outcomes)
                        .ConfigureAwait(false);
                }
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    [NotInParallel("ProcessReattachMetric")]
    public async Task DirectAgentClient_AttachSessionAsync_Reattach_Miss_Records_Missed_And_SendAsync_Spawns_Fresh()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            SessionId sid = new("sess-reattach-miss");
            await SeedActiveProcessSessionAsync(store, sid, agentEpoch: 2, lastSourceLine: 7, SampleIdentity, "vendor-miss")
                .ConfigureAwait(false);

            FakeReattachableProcessHost processHost = new(time);
            InMemoryHarnessDriver driver = CreateEchoDriver(sid);
            ConcurrentQueue<string?> outcomes = new();
            using MeterListener listener = CreateReattachMetricListener(outcomes);
            WorkerMcpServer mcpServer = new();
            await using (mcpServer.ConfigureAwait(false))
            {
                DirectAgentClient client = CreateClient(tempRoot, mcpServer, store, processHost, driver, time);
                await using (client.ConfigureAwait(false))
                {
                    IAgentSession attached = await client.AttachSessionAsync(sid).ConfigureAwait(false);
                    await Assert.That(processHost.ReattachRequests.Count).IsEqualTo(1);
                    await Assert.That(processHost.ReattachRequests[0].AfterLine).IsEqualTo(7UL);
                    await Assert.That(processHost.ReattachRequests[0].ExpectedIdentity).IsEqualTo(SampleIdentity);
                    await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(0);
                    await Assert.That(outcomes.ToArray()).Contains("missed");

                    TurnResult turn = await attached.SendAsync("resume after miss").ConfigureAwait(false);
                    await Assert.That(turn.Outcome).IsEqualTo(TurnOutcome.Success);
                    await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(1);
                    await Assert.That(driver.Connections.Count).IsEqualTo(1);
                    await Assert.That(driver.Connections[0].Spec.IsReattach).IsFalse();
                }
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    [NotInParallel("ProcessReattachMetric")]
    public async Task DirectAgentClient_AttachSessionAsync_Reattached_Handle_Skips_Processed_Lines_And_Processes_New_Ones()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore store = new();
            SessionId sid = new("sess-reattach-lines");
            await SeedActiveProcessSessionAsync(store, sid, agentEpoch: 3, lastSourceLine: 2, SampleIdentity, "vendor-lines")
                .ConfigureAwait(false);

            ScriptedProcessHandle scripted = new((int)SampleIdentity.ProcessId, new FakeProcessSessionScript { ExitAfterInitialOutput = false }, time);
            scripted.EnqueueStdoutLine("old-line-1");
            scripted.EnqueueStdoutLine("old-line-2");
            scripted.EnqueueStdoutLine("new-line-3");

            FakeReattachableProcessHost processHost = new(time);
            processHost.RegisterSupervisedHandle(sid, agentEpoch: 3, new FakeSupervisedProcessHandle(scripted, SampleIdentity, BaseTime.AddMinutes(10)));

            ConcurrentQueue<ulong> seenLines = new();
            InMemoryHarnessDriver driver = new(AgentProviderId.Claude)
            {
                ConnectionOpened = (conn, _, _) => conn.LineHandler = (lineNo, _, _, _) =>
                {
                    seenLines.Enqueue(lineNo);
                    return ValueTask.FromResult<IReadOnlyList<AgentEvent>>([]);
                },
            };

            WorkerMcpServer mcpServer = new();
            await using (mcpServer.ConfigureAwait(false))
            {
                DirectAgentClient client = CreateClient(tempRoot, mcpServer, store, processHost, driver, time);
                await using (client.ConfigureAwait(false))
                {
                    IAgentSession attached = await client.AttachSessionAsync(sid).ConfigureAwait(false);
                    await WaitUntilAsync(() => seenLines.Contains(3UL), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    await Assert.That(seenLines.ToArray()).IsEquivalentTo([3UL]);
                    await Assert.That(attached.CurrentSnapshot.LastProcessedSourceLine).IsGreaterThanOrEqualTo(2UL);
                }
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Condition was not met within {timeout}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10)).ConfigureAwait(false);
        }
    }

    private static async Task AssertReattachSucceededAsync(
        InMemorySessionStore store,
        SessionId sid,
        FakeReattachableProcessHost processHost,
        InMemoryHarnessDriver driver,
        IAgentSession attached,
        ConcurrentQueue<string?> outcomes)
    {
        await Assert.That(processHost.ReattachRequests.Count).IsEqualTo(1);
        ProcessReattachRequest request = processHost.ReattachRequests[0];
        await Assert.That(request.SessionId).IsEqualTo(sid);
        await Assert.That(request.AgentEpoch).IsEqualTo(2UL);
        await Assert.That(request.AfterLine).IsEqualTo(12UL);
        await Assert.That(request.ExpectedIdentity).IsEqualTo(SampleIdentity);
        await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(0);
        await Assert.That(driver.Connections.Count).IsEqualTo(1);
        await Assert.That(driver.Connections[0].Spec.IsReattach).IsTrue();
        await Assert.That(attached.CurrentSnapshot.ActiveProcess).IsEqualTo(SampleIdentity);
        await Assert.That(attached.CurrentSnapshot.ConsecutiveProcessFailures).IsEqualTo(0);
        await Assert.That(outcomes.ToArray()).Contains("succeeded");

        IReadOnlyList<AgentEvent> events = await store.ReadRangeAsync(sid, afterSequence: 0, maxCount: 100)
            .ConfigureAwait(false);
        AgentProcessEvent? reattachedEvent = events.OfType<AgentProcessEvent>()
            .FirstOrDefault(static e => string.Equals(e.Phase, "reattached", StringComparison.Ordinal));
        await Assert.That(reattachedEvent).IsNotNull();
        await Assert.That(reattachedEvent!.ProcessIdentity).IsEqualTo(SampleIdentity);
    }

    private static async Task SeedActiveProcessSessionAsync(
        InMemorySessionStore store,
        SessionId sid,
        ulong agentEpoch,
        ulong lastSourceLine,
        ProcessIdentity identity,
        string vendorSessionId)
    {
        await store.SaveAsync(CreateBaseSnapshot(sid) with
        {
            State = SessionState.WarmIdle,
            VendorSessionId = vendorSessionId,
        }).ConfigureAwait(false);

        await store.AppendAsync(new AgentProcessEvent
        {
            SessionId = sid,
            JournalEpoch = "j1",
            AgentEpoch = agentEpoch,
            SourceLine = lastSourceLine > 1 ? lastSourceLine - 1 : 0,
            EventId = "seed-spawned",
            Phase = "spawned",
            ProcessId = (long)identity.ProcessId,
            ProcessIdentity = identity,
            VendorSessionId = vendorSessionId,
        }).ConfigureAwait(false);

        await store.AppendAsync(new AgentProcessEvent
        {
            SessionId = sid,
            JournalEpoch = "j1",
            AgentEpoch = agentEpoch,
            SourceLine = lastSourceLine,
            EventId = "seed-ready",
            Phase = "ready",
            ProcessId = (long)identity.ProcessId,
            ProcessIdentity = identity,
            VendorSessionId = vendorSessionId,
        }).ConfigureAwait(false);
    }

    private static AgentProcessEvent CreateProcessEvent(
        SessionId sid,
        ulong sequence,
        string phase,
        ProcessIdentity identity) => new()
        {
            SessionId = sid,
            Sequence = sequence,
            JournalEpoch = "j1",
            AgentEpoch = 1,
            EventId = $"p-{phase}-{sequence}",
            Phase = phase,
            ProcessId = identity.ProcessId,
            ProcessIdentity = identity,
        };

    private static AgentProcessEvent CreateExitEvent(
        SessionId sid,
        ulong sequence,
        ProcessExitReason reason) => new()
        {
            SessionId = sid,
            Sequence = sequence,
            JournalEpoch = "j1",
            AgentEpoch = 1,
            EventId = $"exit-{reason}-{sequence}",
            Phase = "exited",
            ExitReason = reason,
        };

    private static SessionSnapshot CreateBaseSnapshot(SessionId sid) => new()
    {
        SessionId = sid,
        Provider = AgentProviderId.Claude,
        State = SessionState.AsleepIdle,
        JournalEpoch = "j1",
        UpdatedAtUtc = BaseTime,
    };

    private static NoticeEvent CreateNoticeEvent(SessionId sid, ulong sequence, ulong agentEpoch, ulong sourceLine) => new()
    {
        SessionId = sid,
        Sequence = sequence,
        JournalEpoch = "j1",
        AgentEpoch = agentEpoch,
        SourceLine = sourceLine,
        EventId = $"n-{sequence}",
        Level = "info",
        Code = "test.line",
        Message = "line tick",
    };

    private static DirectAgentClient CreateClient(
        string tempRoot,
        WorkerMcpServer mcpServer,
        InMemorySessionStore store,
        IProcessHost processHost,
        InMemoryHarnessDriver driver,
        FakeTimeProvider time) => new(new DirectAgentClientOptions
        {
            CapabilityRegistry = new InMemoryCapabilityRegistry(),
            McpServer = mcpServer,
            ProcessHost = processHost,
            Journal = store,
            Registry = store,
            TimeProvider = time,
            Drivers = [driver],
            DefaultWorkingDirectory = tempRoot,
            SessionStateRootDirectory = Path.Combine(tempRoot, "state"),
        });

    private static InMemoryHarnessDriver CreateEchoDriver(SessionId sessionId)
    {
        int turnCounter = 0;
        InMemoryHarnessDriver driver = new(AgentProviderId.Claude);
        driver.ConnectionOpened = (conn, stdin, _) =>
        {
            conn.SendPromptHandler = async (_, sendKey, ct) =>
            {
                int turn = Interlocked.Increment(ref turnCounter);
                await stdin.WriteLineAsync(Encoding.UTF8.GetBytes($"turn:{turn}:{sendKey}"), ct).ConfigureAwait(false);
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
        AgentEvent[] events =
        [
            new TurnEvent
            {
                SessionId = sessionId,
                JournalEpoch = "j1",
                TurnId = turnId,
                IsCompleted = false,
                PromptKey = parts[2],
                SourceTimestampUtc = ts,
                PublishedAtUtc = ts,
                EventId = $"evt-start-{lineNo}",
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

    private static MeterListener CreateReattachMetricListener(ConcurrentQueue<string?> outcomes)
    {
        MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(instrument.Name, AgentSdkDiagnostics.ProcessReattachesMetricName, StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (string.Equals(tag.Key, AgentSdkDiagnostics.ReattachOutcomeTag, StringComparison.Ordinal))
                {
                    outcomes.Enqueue(tag.Value?.ToString());
                }
            }
        });
        listener.Start();
        return listener;
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-reattach-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectorySafe(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed class FakeReattachableProcessHost : IReattachableProcessHost
    {
        private readonly FakeProcessHost _inner;
        private readonly ConcurrentDictionary<(SessionId SessionId, ulong AgentEpoch), ISupervisedProcessHandle> _handles = new();
        private readonly Lock _gate = new();
        private readonly List<ProcessReattachRequest> _reattachRequests = [];

        public FakeReattachableProcessHost(TimeProvider timeProvider) =>
            _inner = new FakeProcessHost(
                timeProvider,
                static _ => new FakeProcessSessionScript
                {
                    ExitAfterInitialOutput = false,
                    StdinResponder = static (line, _) => ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([line]),
                });

        public IReadOnlyList<ProcessLaunchRequest> LaunchRequests => _inner.LaunchRequests;

        public IReadOnlyList<ProcessReattachRequest> ReattachRequests
        {
            get
            {
                lock (_gate)
                {
                    return [.. _reattachRequests];
                }
            }
        }

        public void RegisterSupervisedHandle(SessionId sessionId, ulong agentEpoch, ISupervisedProcessHandle handle) =>
            _handles[(sessionId, agentEpoch)] = handle;

        public Task<IProcessHandle> LaunchAsync(ProcessLaunchRequest request, CancellationToken ct = default) =>
            _inner.LaunchAsync(request, ct);

        public Task<IProcessHandle?> TryReattachAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IProcessHandle?>(_handles.TryGetValue((sessionId, agentEpoch), out ISupervisedProcessHandle? handle) ? handle : null);
        }

        public Task<ISupervisedProcessHandle?> TryReattachAsync(ProcessReattachRequest request, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            ct.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _reattachRequests.Add(request);
            }

            return Task.FromResult(_handles.TryGetValue((request.SessionId, request.AgentEpoch), out ISupervisedProcessHandle? handle) ? handle : null);
        }

        public Task<IReadOnlyList<OrphanProcessInfo>> EnumerateOrphansAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OrphanProcessInfo>>([]);

        public Task<bool> ReapOrphanAsync(SessionId sessionId, ulong agentEpoch, CancellationToken ct = default) =>
            Task.FromResult(false);
    }

    private sealed class FakeSupervisedProcessHandle : ISupervisedProcessHandle
    {
        private readonly ScriptedProcessHandle _inner;

        public FakeSupervisedProcessHandle(
            ScriptedProcessHandle inner,
            ProcessIdentity identity,
            DateTimeOffset leaseExpiresAtUtc)
        {
            _inner = inner;
            Identity = identity;
            LeaseExpiresAtUtc = leaseExpiresAtUtc;
        }

        public int ProcessId => _inner.ProcessId;

        public ProcessIdentity Identity { get; }

        public DateTimeOffset LeaseExpiresAtUtc { get; private set; }

        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default) =>
            _inner.WriteLineAsync(line, ct);

        public IAsyncEnumerable<TimestampedLine> ReadLinesAsync(ulong afterLine = 0, CancellationToken ct = default) =>
            _inner.ReadLinesAsync(afterLine, ct);

        public IAsyncEnumerable<string> ReadStderrAsync(CancellationToken ct = default) =>
            _inner.ReadStderrAsync(ct);

        public IAsyncEnumerable<TimestampedLine> ReadStderrLinesAsync(ulong afterLine = 0, CancellationToken ct = default) =>
            EmptyTimestampedLines.Instance;

        public Task SignalAsync(ProcessSignal signal, CancellationToken ct = default) =>
            _inner.SignalAsync(signal, ct);

        public Task<ProcessExitInfo> WaitForExitAsync(CancellationToken ct = default) =>
            _inner.WaitForExitAsync(ct);

        public Task<DateTimeOffset> RenewLeaseAsync(TimeSpan? extension = null, CancellationToken ct = default)
        {
            LeaseExpiresAtUtc = LeaseExpiresAtUtc.Add(extension ?? TimeSpan.FromMinutes(5));
            return Task.FromResult(LeaseExpiresAtUtc);
        }

        public Task DetachAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    private sealed class EmptyTimestampedLines : IAsyncEnumerable<TimestampedLine>, IAsyncEnumerator<TimestampedLine>
    {
        public static readonly EmptyTimestampedLines Instance = new();

        public TimestampedLine Current => EmptyLine;

        private static readonly TimestampedLine EmptyLine = new(0, DateTimeOffset.UnixEpoch, ReadOnlyMemory<byte>.Empty);

        public IAsyncEnumerator<TimestampedLine> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
