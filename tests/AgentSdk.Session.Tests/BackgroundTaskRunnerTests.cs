using System.Collections.Concurrent;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Harness.Claude;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Runtime;
using AgentSdk.Session.Storage;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class BackgroundTaskRunnerTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task RunDetached_Suppresses_Caller_AsyncLocal_And_Restores_Flow()
    {
        AsyncLocal<string?> ambient = new() { Value = "caller-task" };
        string? observedBeforeAwait = "sentinel";
        string? observedAfterAwait = "sentinel";

        Task detached = BackgroundTaskRunner.RunDetached(async () =>
        {
            observedBeforeAwait = ambient.Value;
            await Task.Yield();
            observedAfterAwait = ambient.Value;
        });

        await Assert.That(ExecutionContext.IsFlowSuppressed()).IsFalse();
        await Assert.That(ambient.Value).IsEqualTo("caller-task");

        await detached.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

        await Assert.That(observedBeforeAwait).IsNull();
        await Assert.That(observedAfterAwait).IsNull();
    }

    [Test]
    public async Task RunDetached_When_Flow_Already_Suppressed_Completes_Cleanly()
    {
        AsyncLocal<string?> ambient = new() { Value = "caller-already-suppressed" };
        string? observed = "sentinel";
        Task detached;

        using (ExecutionContext.SuppressFlow())
        {
            detached = BackgroundTaskRunner.RunDetached(() =>
            {
                observed = ambient.Value;
                return Task.CompletedTask;
            });
        }

        await Assert.That(ExecutionContext.IsFlowSuppressed()).IsFalse();
        await detached.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.That(observed).IsNull();
    }

    [Test]
    public async Task CreateDetachedTimer_Suppresses_Caller_AsyncLocal_And_Restores_Flow()
    {
        AsyncLocal<string?> ambient = new() { Value = "caller-timer" };
        TaskCompletionSource<string?> fired = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using ITimer timer = BackgroundTaskRunner.CreateDetachedTimer(
            TimeProvider.System,
            state =>
            {
                (AsyncLocal<string?> local, TaskCompletionSource<string?> tcs) =
                    ((AsyncLocal<string?>, TaskCompletionSource<string?>))state!;
                tcs.TrySetResult(local.Value);
            },
            state: (ambient, fired),
            TimeSpan.FromMilliseconds(10),
            Timeout.InfiniteTimeSpan);

        await Assert.That(ExecutionContext.IsFlowSuppressed()).IsFalse();
        await Assert.That(ambient.Value).IsEqualTo("caller-timer");

        string? observed = await fired.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        await Assert.That(observed).IsNull();
    }

    [Test]
    public async Task CreateDetachedTimer_When_Flow_Already_Suppressed_Completes_Cleanly()
    {
        AsyncLocal<string?> ambient = new() { Value = "caller-timer-suppressed" };
        TaskCompletionSource<string?> fired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ITimer timer;

        using (ExecutionContext.SuppressFlow())
        {
            timer = BackgroundTaskRunner.CreateDetachedTimer(
                TimeProvider.System,
                state =>
                {
                    (AsyncLocal<string?> local, TaskCompletionSource<string?> tcs) =
                        ((AsyncLocal<string?>, TaskCompletionSource<string?>))state!;
                    tcs.TrySetResult(local.Value);
                },
                state: (ambient, fired),
                TimeSpan.FromMilliseconds(10),
                Timeout.InfiniteTimeSpan);
        }

        try
        {
            await Assert.That(ExecutionContext.IsFlowSuppressed()).IsFalse();
            string? observed = await fired.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await Assert.That(observed).IsNull();
        }
        finally
        {
            timer.Dispose();
        }
    }

    [Test]
    public async Task SessionWatchdogController_Callbacks_Do_Not_Capture_Caller_AsyncLocal()
    {
        AsyncLocal<string?> ambient = new() { Value = "caller-watchdog" };
        TaskCompletionSource<string?> idleObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<(ulong Epoch, SessionWatchdogController.WatchdogReason Reason, string? TurnId, string? Ambient)>
            turnObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);

        SessionRuntimeOptions options = CreateDummyRuntimeOptions(
            idleSleepTimeout: TimeSpan.FromMilliseconds(15),
            turnStallTimeout: TimeSpan.FromMilliseconds(15),
            maxProcessUptime: TimeSpan.FromMilliseconds(15),
            maxSessionLifetime: TimeSpan.FromMilliseconds(15));

        SessionWatchdogController controller = new(
            options,
            AgentProviderId.Claude,
            TimeProvider.System,
            onIdleFired: () => idleObserved.TrySetResult(ambient.Value),
            onWatchdogExpired: (epoch, reason, turnId) =>
            {
                if (reason == SessionWatchdogController.WatchdogReason.TurnTimeout)
                {
                    turnObserved.TrySetResult((epoch, reason, turnId, ambient.Value));
                }
            });

        try
        {
            controller.ArmIdleTimer(closed: false, hasProcess: true);
            controller.ArmTurnWatchdogs(epoch: 7, turnId: "turn-abc", turnTimeout: TimeSpan.FromMilliseconds(15));

            await Assert.That(ExecutionContext.IsFlowSuppressed()).IsFalse();
            await Assert.That(ambient.Value).IsEqualTo("caller-watchdog");

            string? idleValue = await idleObserved.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var turnResult = await turnObserved.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            await Assert.That(idleValue).IsNull();
            await Assert.That(turnResult.Epoch).IsEqualTo(7UL);
            await Assert.That(turnResult.Reason).IsEqualTo(SessionWatchdogController.WatchdogReason.TurnTimeout);
            await Assert.That(turnResult.TurnId).IsEqualTo("turn-abc");
            await Assert.That(turnResult.Ambient).IsNull();
        }
        finally
        {
            controller.DisposeAllTimers();
        }
    }

    [Test]
    public async Task WatchdogController_HoldTimer_Uses_Monotonic_Deadline_Across_Repeat_And_Pause()
    {
        FakeTimeProvider time = new(BaseTime);
        List<(ulong Epoch, SessionWatchdogController.WatchdogReason Reason, string? Token)> fired = [];
        SessionRuntimeOptions options = CreateDummyRuntimeOptions(
            idleSleepTimeout: TimeSpan.FromMinutes(1),
            turnStallTimeout: TimeSpan.FromMinutes(2),
            maxProcessUptime: null,
            maxSessionLifetime: null) with
        {
            BackgroundTaskHoldTimeout = TimeSpan.FromSeconds(10),
            AutonomousTurnGraceWindow = TimeSpan.FromSeconds(3),
            TimeProvider = time,
        };

        SessionWatchdogController controller = new(
            options,
            AgentProviderId.Claude,
            time,
            onIdleFired: static () => { },
            onWatchdogExpired: (epoch, reason, token) => fired.Add((epoch, reason, token)));

        try
        {
            bool armed1 = controller.TryArmBackgroundTaskHoldTimer(epoch: 1, closed: false, hasProcess: true, out bool expired1);
            await Assert.That(armed1).IsTrue();
            await Assert.That(expired1).IsFalse();
            await Assert.That(controller.IsBackgroundTaskHoldArmed).IsTrue();

            time.Advance(TimeSpan.FromSeconds(4));
            bool armedRepeat = controller.TryArmBackgroundTaskHoldTimer(epoch: 1, closed: false, hasProcess: true, out bool expiredRepeat);
            await Assert.That(armedRepeat).IsTrue();
            await Assert.That(expiredRepeat).IsFalse();

            controller.PauseBackgroundTaskHoldTimer();
            await Assert.That(controller.IsBackgroundTaskHoldArmed).IsFalse();

            time.Advance(TimeSpan.FromSeconds(3)); // 7s elapsed total
            bool rearmed = controller.TryArmBackgroundTaskHoldTimer(epoch: 1, closed: false, hasProcess: true, out bool expiredRearm);
            await Assert.That(rearmed).IsTrue();
            await Assert.That(expiredRearm).IsFalse();

            time.Advance(TimeSpan.FromSeconds(2)); // 9s elapsed total
            await Assert.That(fired.Count).IsEqualTo(0);

            time.Advance(TimeSpan.FromSeconds(1)); // 10s elapsed total -> should fire!
            await Assert.That(fired.Count).IsEqualTo(1);
            await Assert.That(fired[0].Reason).IsEqualTo(SessionWatchdogController.WatchdogReason.BackgroundTaskHoldTimeout);
            await Assert.That(controller.TryConsumeHoldTimer(epoch: 1, token: "wrong-token")).IsFalse();
            await Assert.That(controller.TryConsumeHoldTimer(epoch: 1, token: fired[0].Token)).IsTrue();
            await Assert.That(controller.TryConsumeHoldTimer(epoch: 1, token: fired[0].Token)).IsFalse();
            await VerifyGraceTimerCycleAsync(controller, time, fired).ConfigureAwait(false);
        }
        finally
        {
            controller.DisposeBackgroundTaskTimers();
            controller.DisposeAllTimers();
        }
    }

    private static async Task VerifyGraceTimerCycleAsync(
        SessionWatchdogController controller,
        FakeTimeProvider time,
        List<(ulong Epoch, SessionWatchdogController.WatchdogReason Reason, string? Token)> fired)
    {
        bool graceArmed = controller.ArmAutonomousTurnGraceTimer(epoch: 1, closed: false, hasProcess: true);
        await Assert.That(graceArmed).IsTrue();
        await Assert.That(controller.IsInAutonomousTurnGraceWindow).IsTrue();

        time.Advance(TimeSpan.FromSeconds(3));
        await Assert.That(fired.Count).IsEqualTo(2);
        await Assert.That(fired[1].Reason).IsEqualTo(SessionWatchdogController.WatchdogReason.AutonomousTurnGraceExpired);
        await Assert.That(controller.TryConsumeGraceTimer(epoch: 1, token: fired[1].Token)).IsTrue();
        await Assert.That(controller.IsInAutonomousTurnGraceWindow).IsFalse();
    }

    [Test]
    public async Task WatchdogController_HoldTimer_Reports_AlreadyExpired_When_Paused_Past_Deadline()
    {
        FakeTimeProvider time = new(BaseTime);
        SessionRuntimeOptions options = CreateDummyRuntimeOptions(
            idleSleepTimeout: null,
            turnStallTimeout: TimeSpan.FromMinutes(2),
            maxProcessUptime: null,
            maxSessionLifetime: null) with
        {
            BackgroundTaskHoldTimeout = TimeSpan.FromSeconds(5),
            TimeProvider = time,
        };

        SessionWatchdogController controller = new(
            options,
            AgentProviderId.Claude,
            time,
            onIdleFired: static () => { },
            onWatchdogExpired: static (_, _, _) => { });

        try
        {
            _ = controller.TryArmBackgroundTaskHoldTimer(epoch: 1, closed: false, hasProcess: true, out bool _);
            controller.PauseBackgroundTaskHoldTimer();
            time.Advance(TimeSpan.FromSeconds(6));

            bool rearmed = controller.TryArmBackgroundTaskHoldTimer(epoch: 1, closed: false, hasProcess: true, out bool alreadyExpired);
            await Assert.That(rearmed).IsFalse();
            await Assert.That(alreadyExpired).IsTrue();
        }
        finally
        {
            controller.DisposeAllTimers();
        }
    }

    [Test]
    public async Task SessionRuntime_ActorLoop_And_IdleWatchdog_Do_Not_Capture_Caller_AsyncLocal()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            AsyncLocal<string?> ambient = new() { Value = "caller-runtime" };
            FakeTimeProvider time = new(BaseTime);
            InMemorySessionStore innerStore = new();
            ObservingSessionJournal journal = new(innerStore, ambient);
            SessionRuntime runtime = CreateObservedRuntime(tempRoot, time, innerStore, journal);

            try
            {
                await Assert.That(ExecutionContext.IsFlowSuppressed()).IsFalse();
                await Assert.That(ambient.Value).IsEqualTo("caller-runtime");

                TurnResult turn = await runtime.SendAsync("Hello").ConfigureAwait(false);
                await Assert.That(turn.Outcome).IsEqualTo(TurnOutcome.Success);
                await Assert.That(journal.ObservedValues.Count).IsGreaterThan(0);

                time.Advance(TimeSpan.FromMinutes(2));
                await WaitUntilAsync(
                    () => runtime.CurrentSnapshot.State == SessionState.AsleepIdle,
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                await Assert.That(journal.ObservedValues.All(static v => v is null)).IsTrue();
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static SessionRuntime CreateObservedRuntime(
        string tempRoot,
        FakeTimeProvider time,
        InMemorySessionStore store,
        ObservingSessionJournal journal)
    {
        string claudeExe = CreateExecutable(Path.Combine(tempRoot, "bin", "claude"));
        ClaudeHarnessDriver driver = new(claudeExe, time);
        FakeProcessHost processHost = new(time, _ => CreateClaudeScript("vendor-ctx-1", "ok"));
        return new SessionRuntime(new SessionRuntimeOptions
        {
            InitialSnapshot = new SessionSnapshot
            {
                SessionId = new SessionId("sess-asynclocal"),
                Provider = AgentProviderId.Claude,
                State = SessionState.AsleepIdle,
                UpdatedAtUtc = BaseTime,
            },
            Driver = driver,
            ProcessHost = processHost,
            Journal = journal,
            Registry = store,
            PermissionPolicy = new CompiledToolPermissionPolicy(
                new ToolPolicySpec { Allowed = [ToolCapability.FileRead] },
                Path.Combine(tempRoot, "workspace")),
            WorkingDirectory = Path.Combine(tempRoot, "workspace"),
            ConfigDirectory = Path.Combine(tempRoot, "config"),
            TempDirectory = Path.Combine(tempRoot, "tmp"),
            SystemPromptSnapshot = "Test system prompt.",
            IdleSleepTimeout = TimeSpan.FromMinutes(2),
            TimeProvider = time,
        });
    }

    private static SessionRuntimeOptions CreateDummyRuntimeOptions(
        TimeSpan? idleSleepTimeout,
        TimeSpan turnStallTimeout,
        TimeSpan? maxProcessUptime,
        TimeSpan? maxSessionLifetime)
    {
        string tempRoot = Path.GetTempPath();
        InMemorySessionStore store = new();
        return new SessionRuntimeOptions
        {
            InitialSnapshot = new SessionSnapshot
            {
                SessionId = new SessionId("sess-watchdog-ctx"),
                Provider = AgentProviderId.Claude,
                State = SessionState.WarmIdle,
                UpdatedAtUtc = BaseTime,
            },
            Driver = new ClaudeHarnessDriver("claude", TimeProvider.System),
            ProcessHost = new FakeProcessHost(TimeProvider.System, _ => new FakeProcessSessionScript()),
            Journal = store,
            Registry = store,
            PermissionPolicy = new CompiledToolPermissionPolicy(
                new ToolPolicySpec { Allowed = [ToolCapability.FileRead] },
                tempRoot),
            WorkingDirectory = tempRoot,
            ConfigDirectory = tempRoot,
            TempDirectory = tempRoot,
            SystemPromptSnapshot = "Test system prompt.",
            IdleSleepTimeout = idleSleepTimeout,
            TurnStallTimeout = turnStallTimeout,
            MaxProcessUptime = maxProcessUptime,
            MaxSessionLifetime = maxSessionLifetime,
            TimeProvider = TimeProvider.System,
        };
    }

    private static FakeProcessSessionScript CreateClaudeScript(string vendorSessionId, string text) => new()
    {
        ExitAfterInitialOutput = false,
        StdinResponder = (line, _) =>
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            string type = doc.RootElement.GetProperty("type").GetString()!;

            if (string.Equals(type, "control_request", StringComparison.Ordinal))
            {
                string init = $$"""{"type":"system","subtype":"init","session_id":"{{vendorSessionId}}","model":"claude-test","claude_code_version":"1.0"}""";
                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([FakeProcessSessionScript.Utf8(init)]);
            }

            if (string.Equals(type, "user", StringComparison.Ordinal))
            {
                string assistantLine = JsonSerializer.Serialize(new
                {
                    type = "assistant",
                    message = new
                    {
                        id = "msg-1",
                        model = "claude-test",
                        content = new[] { new { type = "text", text } },
                    },
                });
                string resultLine = JsonSerializer.Serialize(new
                {
                    type = "result",
                    subtype = "success",
                    result = text,
                    stop_reason = "end_turn",
                    duration_ms = 12,
                    total_cost_usd = 0.01,
                    usage = new
                    {
                        input_tokens = 10,
                        output_tokens = 5,
                        cache_read_input_tokens = 0,
                        cache_creation_input_tokens = 0,
                    },
                });
                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>(
                [
                    FakeProcessSessionScript.Utf8(assistantLine),
                    FakeProcessSessionScript.Utf8(resultLine),
                ]);
            }

            return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([]);
        },
    };

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(15)).ConfigureAwait(false);
        }

        throw new TimeoutException($"Condition was not satisfied within {timeout}.");
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), string.Concat("agentsdk-ctx-test-", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CreateExecutable(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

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
        }
    }

    private sealed class ObservingSessionJournal(ISessionJournal inner, AsyncLocal<string?> ambient) : ISessionJournal
    {
        public ConcurrentQueue<string?> ObservedValues { get; } = new();

        public Task<AgentEvent> AppendAsync(
            AgentEvent evt,
            ulong? expectedLastSequence = null,
            CancellationToken ct = default)
        {
            ObservedValues.Enqueue(ambient.Value);
            return inner.AppendAsync(evt, expectedLastSequence, ct);
        }

        public Task<IReadOnlyList<AgentEvent>> ReadRangeAsync(
            SessionId sessionId,
            ulong afterSequence = 0,
            int maxCount = 1000,
            CancellationToken ct = default) =>
            inner.ReadRangeAsync(sessionId, afterSequence, maxCount, ct);

        public Task<ulong> GetLastSequenceAsync(SessionId sessionId, CancellationToken ct = default) =>
            inner.GetLastSequenceAsync(sessionId, ct);

        public IAsyncEnumerable<AgentEvent> WatchAsync(
            SessionId sessionId,
            ulong afterSequence = 0,
            CancellationToken ct = default) =>
            inner.WatchAsync(sessionId, afterSequence, ct);
    }
}
