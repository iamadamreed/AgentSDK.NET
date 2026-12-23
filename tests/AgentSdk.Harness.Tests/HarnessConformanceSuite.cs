using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public abstract class HarnessConformanceSuite<TDriver>
    where TDriver : IHarnessDriver
{
    protected static readonly DateTimeOffset BaseTime = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);

    protected abstract AgentProviderId ExpectedProviderId { get; }

    protected abstract string RawShellToolName { get; }

    protected abstract TDriver CreateDriver(string fakeExecutablePath, TimeProvider timeProvider);

    protected abstract void AssertTelemetryOptOut(AgentLaunchPlan plan, HarnessStartSpec spec);

    protected abstract void AssertIsolation(AgentLaunchPlan plan, HarnessStartSpec spec);

    protected abstract void AssertModeLaunchPlan(AgentLaunchPlan plan, HarnessStartSpec spec);

    protected abstract Task<IReadOnlyList<AgentEvent>> CompleteHandshakeAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        Func<ulong> nextLine,
        DateTimeOffset now);

    protected abstract Task<IReadOnlyList<AgentEvent>> DriveTurnWithUsageAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        PromptInput prompt,
        string sendKey,
        string deltaText,
        ulong inputTokens,
        ulong outputTokens,
        ulong cacheReadTokens,
        ulong cacheWriteTokens,
        Func<ulong> nextLine,
        DateTimeOffset now);

    protected abstract Task<IReadOnlyList<AgentEvent>> DrivePermissionRequestAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        string requestId,
        string rawToolName,
        ulong lineNumber,
        DateTimeOffset now);

    protected abstract void AssertPermissionResponse(ReadOnlyMemory<byte> frame, bool expectedAllowed);

    protected abstract Task<IReadOnlyList<AgentEvent>> DriveYieldTurnAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        string sendKey,
        Func<ulong> nextLine,
        DateTimeOffset now);

    protected abstract Task<IReadOnlyList<AgentEvent>> DriveCancelTurnAsync(
        IHarnessConnection connection,
        RecordingLineWriter stdin,
        string sendKey,
        Func<ulong> nextLine,
        DateTimeOffset now);

    [Test]
    public async Task ProviderId_Matches_Expected()
    {
        using TempSandbox sandbox = new();
        TDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));

        await Assert.That(driver.ProviderId).IsEqualTo(ExpectedProviderId);
    }

    [Test]
    public async Task PlanLaunch_Isolates_Environment_With_Zero_Host_Leakage_And_Telemetry_OptOut()
    {
        string sentinelName = $"AGENTSDK_HOST_SENTINEL_{Guid.NewGuid():N}";
        using TempSandbox sandbox = new();
        try
        {
            Environment.SetEnvironmentVariable(sentinelName, "host-secret-value");

            TDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));
            HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New);

            AgentLaunchPlan plan = driver.PlanLaunch(spec);

            await Assert.That(plan.Environment.ContainsKey(sentinelName)).IsFalse();
            await Assert.That(plan.Environment.ContainsKey("HOME")).IsTrue();
            await Assert.That(plan.Environment["TMPDIR"]).IsEqualTo(spec.TempDirectory);
            await Assert.That(plan.WorkingDirectory).IsEqualTo(spec.WorkingDirectory);

            AssertIsolation(plan, spec);
            AssertTelemetryOptOut(plan, spec);
        }
        finally
        {
            Environment.SetEnvironmentVariable(sentinelName, null);
        }
    }

    [Test]
    [Arguments(StartMode.New)]
    [Arguments(StartMode.Resume)]
    [Arguments(StartMode.Fork)]
    public async Task PlanLaunch_Supports_New_Resume_And_Fork_Modes(StartMode mode)
    {
        using TempSandbox sandbox = new();
        TDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));
        HarnessStartSpec spec = sandbox.CreateSpec(
            mode,
            sourceVendorSessionId: mode == StartMode.Fork ? "src-vendor-session" : null);

        AgentLaunchPlan plan = driver.PlanLaunch(spec);

        await Assert.That(plan.ExecutablePath).IsNotEmpty();
        AssertModeLaunchPlan(plan, spec);
    }

    [Test]
    public async Task PlanLaunch_Fork_Without_SourceVendorSessionId_Throws()
    {
        using TempSandbox sandbox = new();
        TDriver driver = CreateDriver(sandbox.FakeExecutablePath, new FakeTimeProvider(BaseTime));
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.Fork, sourceVendorSessionId: null);

        await Assert.That(() => driver.PlanLaunch(spec)).Throws<ArgumentException>();
    }

    [Test]
    public async Task OpenConnectionAsync_Is_NonBlocking_And_Writes_Handshake_Frame()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        TDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New);
        RecordingLineWriter stdin = new();
        DelegatePermissionCallback permissionCallback = new((_, _) =>
            ValueTask.FromResult(new ToolPermissionDecision(Allowed: true)));

        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        IHarnessConnection connection = await driver
            .OpenConnectionAsync(spec, stdin, permissionCallback, cts.Token)
            .ConfigureAwait(false);

        try
        {
            await Assert.That(stdin.Frames.Count).IsEqualTo(1);
            await Assert.That(connection.IsQuiet).IsTrue();
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Warm_MultiTurn_Streaming_Computes_CacheReadRatio()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        TDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New);
        RecordingLineWriter stdin = new();
        DelegatePermissionCallback permissionCallback = new((_, _) =>
            ValueTask.FromResult(new ToolPermissionDecision(Allowed: true)));

        IHarnessConnection connection = await driver
            .OpenConnectionAsync(spec, stdin, permissionCallback)
            .ConfigureAwait(false);

        try
        {
            ulong line = 0;
            ulong NextLine() => ++line;

            IReadOnlyList<AgentEvent> handshakeEvents = await CompleteHandshakeAsync(
                connection,
                stdin,
                NextLine,
                timeProvider.GetUtcNow()).ConfigureAwait(false);

            await Assert.That(handshakeEvents.OfType<AgentProcessEvent>().Any(static e => string.Equals(e.Phase, "ready", StringComparison.Ordinal))).IsTrue();

            IReadOnlyList<AgentEvent> turn1Events = await DriveTurnWithUsageAsync(
                connection,
                stdin,
                PromptInput.FromText("first prompt"),
                "send-1",
                "turn1-reply",
                inputTokens: 200,
                outputTokens: 50,
                cacheReadTokens: 800,
                cacheWriteTokens: 0,
                NextLine,
                timeProvider.GetUtcNow()).ConfigureAwait(false);
            await AssertSuccessfulTurnAsync(connection, turn1Events, "turn1-reply", 0.8).ConfigureAwait(false);

            timeProvider.Advance(TimeSpan.FromSeconds(2));

            IReadOnlyList<AgentEvent> turn2Events = await DriveTurnWithUsageAsync(
                connection,
                stdin,
                PromptInput.FromText("second prompt"),
                "send-2",
                "turn2-reply",
                inputTokens: 100,
                outputTokens: 30,
                cacheReadTokens: 900,
                cacheWriteTokens: 0,
                NextLine,
                timeProvider.GetUtcNow()).ConfigureAwait(false);
            await AssertSuccessfulTurnAsync(connection, turn2Events, "turn2-reply", 0.9).ConfigureAwait(false);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task AssertSuccessfulTurnAsync(
        IHarnessConnection connection,
        IReadOnlyList<AgentEvent> turnEvents,
        string expectedDelta,
        double expectedCacheReadRatio)
    {
        await Assert.That(turnEvents.OfType<ContentDeltaEvent>().Any(e => string.Equals(e.DeltaText, expectedDelta, StringComparison.Ordinal))).IsTrue();
        UsageObservedEvent usage = turnEvents.OfType<UsageObservedEvent>().Single();
        await Assert.That(Math.Abs(usage.CacheReadRatio - expectedCacheReadRatio)).IsLessThan(1e-9);
        await Assert.That(turnEvents.OfType<TurnEvent>().Single().Outcome).IsEqualTo(TurnOutcome.Success);
        await Assert.That(connection.IsQuiet).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Runtime_Permission_Callback_Routes_Allow_And_Deny_Decisions(bool allow)
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        TDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New);
        RecordingLineWriter stdin = new();
        ToolPermissionRequest? capturedRequest = null;

        DelegatePermissionCallback permissionCallback = new((request, _) =>
        {
            capturedRequest = request;
            return ValueTask.FromResult(new ToolPermissionDecision(
                Allowed: allow,
                Reason: allow ? null : "blocked by policy"));
        });

        IHarnessConnection connection = await driver
            .OpenConnectionAsync(spec, stdin, permissionCallback)
            .ConfigureAwait(false);

        try
        {
            ulong line = 0;
            ulong NextLine() => ++line;

            await CompleteHandshakeAsync(connection, stdin, NextLine, timeProvider.GetUtcNow()).ConfigureAwait(false);
            int framesBefore = stdin.Frames.Count;

            await DrivePermissionRequestAsync(
                connection,
                stdin,
                "perm-req-1",
                RawShellToolName,
                NextLine(),
                timeProvider.GetUtcNow()).ConfigureAwait(false);

            await Assert.That(capturedRequest).IsNotNull();
            await Assert.That(capturedRequest!.CanonicalKind).IsEqualTo(CanonicalToolKind.ShellExec);
            await Assert.That(stdin.Frames.Count).IsEqualTo(framesBefore + 1);

            AssertPermissionResponse(stdin.Frames[^1], allow);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task YieldWait_ToolOutput_Maps_To_TurnOutcome_Yielded()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        TDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New);
        RecordingLineWriter stdin = new();
        DelegatePermissionCallback permissionCallback = new((_, _) =>
            ValueTask.FromResult(new ToolPermissionDecision(Allowed: true)));

        IHarnessConnection connection = await driver
            .OpenConnectionAsync(spec, stdin, permissionCallback)
            .ConfigureAwait(false);

        try
        {
            ulong line = 0;
            ulong NextLine() => ++line;

            await CompleteHandshakeAsync(connection, stdin, NextLine, timeProvider.GetUtcNow()).ConfigureAwait(false);
            IReadOnlyList<AgentEvent> events = await DriveYieldTurnAsync(
                connection,
                stdin,
                "yield-send",
                NextLine,
                timeProvider.GetUtcNow()).ConfigureAwait(false);

            TurnEvent turnEvent = events.OfType<TurnEvent>().Single();
            await Assert.That(turnEvent.Outcome).IsEqualTo(TurnOutcome.Yielded);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task CancelTurnAsync_Sends_Cancel_Frame_And_Completes_As_Interrupted()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        TDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New);
        RecordingLineWriter stdin = new();
        DelegatePermissionCallback permissionCallback = new((_, _) =>
            ValueTask.FromResult(new ToolPermissionDecision(Allowed: true)));

        IHarnessConnection connection = await driver
            .OpenConnectionAsync(spec, stdin, permissionCallback)
            .ConfigureAwait(false);

        try
        {
            ulong line = 0;
            ulong NextLine() => ++line;

            await CompleteHandshakeAsync(connection, stdin, NextLine, timeProvider.GetUtcNow()).ConfigureAwait(false);
            IReadOnlyList<AgentEvent> events = await DriveCancelTurnAsync(
                connection,
                stdin,
                "cancel-send",
                NextLine,
                timeProvider.GetUtcNow()).ConfigureAwait(false);

            TurnEvent turnEvent = events.OfType<TurnEvent>().Single();
            await Assert.That(turnEvent.Outcome).IsEqualTo(TurnOutcome.Interrupted);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task Replayed_LineNumbers_Are_Deduplicated()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        TDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New);
        RecordingLineWriter stdin = new();
        DelegatePermissionCallback permissionCallback = new((_, _) =>
            ValueTask.FromResult(new ToolPermissionDecision(Allowed: true)));

        IHarnessConnection connection = await driver
            .OpenConnectionAsync(spec, stdin, permissionCallback)
            .ConfigureAwait(false);

        try
        {
            ulong line = 0;
            ulong NextLine() => ++line;

            IReadOnlyList<AgentEvent> firstHandshake = await CompleteHandshakeAsync(
                connection,
                stdin,
                NextLine,
                timeProvider.GetUtcNow()).ConfigureAwait(false);

            await Assert.That(firstHandshake.Count).IsGreaterThan(0);

            // Replay an already-processed line number.
            IReadOnlyList<AgentEvent> duplicate = await connection
                .OnLineAsync(lineNumber: 1, "{}"u8.ToArray(), timeProvider.GetUtcNow())
                .ConfigureAwait(false);

            await Assert.That(duplicate.Count).IsEqualTo(0);

            // Replay the exact last seen line number.
            IReadOnlyList<AgentEvent> duplicateExact = await connection
                .OnLineAsync(lineNumber: line, "{}"u8.ToArray(), timeProvider.GetUtcNow())
                .ConfigureAwait(false);

            await Assert.That(duplicateExact.Count).IsEqualTo(0);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task OnProcessExit_During_Active_Turn_Emits_Exited_And_ProcessExit_TurnEvent()
    {
        using TempSandbox sandbox = new();
        FakeTimeProvider timeProvider = new(BaseTime);
        TDriver driver = CreateDriver(sandbox.FakeExecutablePath, timeProvider);
        HarnessStartSpec spec = sandbox.CreateSpec(StartMode.New);
        RecordingLineWriter stdin = new();
        DelegatePermissionCallback permissionCallback = new((_, _) =>
            ValueTask.FromResult(new ToolPermissionDecision(Allowed: true)));

        IHarnessConnection connection = await driver
            .OpenConnectionAsync(spec, stdin, permissionCallback)
            .ConfigureAwait(false);

        try
        {
            ulong line = 0;
            ulong NextLine() => ++line;

            await CompleteHandshakeAsync(connection, stdin, NextLine, timeProvider.GetUtcNow()).ConfigureAwait(false);
            await connection.SendPromptAsync(PromptInput.FromText("in-flight"), "exit-send").ConfigureAwait(false);

            IReadOnlyList<AgentEvent> exitEvents = connection.OnProcessExit(
                new ProcessExitInfo(137, ProcessExitReason.Oom, "killed"));

            AgentProcessEvent processEvent = exitEvents.OfType<AgentProcessEvent>().Single();
            TurnEvent turnEvent = exitEvents.OfType<TurnEvent>().Single();

            await Assert.That(processEvent.Phase).IsEqualTo("exited");
            await Assert.That(processEvent.ExitReason).IsEqualTo(ProcessExitReason.Oom);
            await Assert.That(processEvent.ExitCode).IsEqualTo(137);
            await Assert.That(turnEvent.Outcome).IsEqualTo(TurnOutcome.ProcessExit);
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    protected static long ReadJsonRpcId(ReadOnlyMemory<byte> frame)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        return doc.RootElement.GetProperty("id").GetInt64();
    }

    protected static string? ReadJsonRpcMethod(ReadOnlyMemory<byte> frame)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        return doc.RootElement.TryGetProperty("method", out JsonElement method)
            ? method.GetString()
            : null;
    }

    protected sealed class RecordingLineWriter : ILineWriter
    {
        private readonly List<ReadOnlyMemory<byte>> _frames = [];

        public IReadOnlyList<ReadOnlyMemory<byte>> Frames => _frames;

        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default)
        {
            _frames.Add(line.ToArray());
            return ValueTask.CompletedTask;
        }
    }

    protected sealed class DelegatePermissionCallback(
        Func<ToolPermissionRequest, CancellationToken, ValueTask<ToolPermissionDecision>> handler)
        : IRuntimePermissionCallback
    {
        public ValueTask<ToolPermissionDecision> EvaluateAsync(
            ToolPermissionRequest request,
            CancellationToken ct = default) => handler(request, ct);
    }

    protected sealed class TempSandbox : IDisposable
    {
        public TempSandbox()
        {
            RootDirectory = Path.Combine(Path.GetTempPath(), $"agentsdk-harness-test-{Guid.NewGuid():N}");
            WorkingDirectory = Path.Combine(RootDirectory, "work");
            ConfigDirectory = Path.Combine(RootDirectory, "config");
            TempDirectory = Path.Combine(RootDirectory, "tmp");

            Directory.CreateDirectory(WorkingDirectory);
            Directory.CreateDirectory(ConfigDirectory);
            Directory.CreateDirectory(TempDirectory);

            FakeExecutablePath = CreateDummyExecutable(RootDirectory);
        }

        public string RootDirectory { get; }
        public string WorkingDirectory { get; }
        public string ConfigDirectory { get; }
        public string TempDirectory { get; }
        public string FakeExecutablePath { get; }

        public HarnessStartSpec CreateSpec(
            StartMode mode,
            string? sourceVendorSessionId = null,
            bool disableBackgroundTasks = true,
            IReadOnlyList<McpServerConfig>? mcpServers = null,
            MaterializedBundle? bundle = null,
            ReasoningEffort? effort = null,
            string? model = "test-model",
            string systemPromptSnapshot = "You are a helpful agent.",
            string? outputJsonSchema = null,
            IReadOnlyList<string>? allowedTools = null,
            IReadOnlyList<string>? disallowedTools = null) =>
            new()
            {
                SessionId = new SessionId("test-session"),
                AgentEpoch = 1,
                Mode = mode,
                VendorSessionId = "vendor-session-1",
                SourceVendorSessionId = sourceVendorSessionId,
                WorkingDirectory = WorkingDirectory,
                ConfigDirectory = ConfigDirectory,
                TempDirectory = TempDirectory,
                DisableBackgroundTasks = disableBackgroundTasks,
                McpServers = mcpServers ?? [],
                Bundle = bundle,
                Effort = effort,
                Model = model,
                SystemPromptSnapshot = systemPromptSnapshot,
                OutputJsonSchema = outputJsonSchema,
                AllowedTools = allowedTools ?? [],
                DisallowedTools = disallowedTools ?? [],
            };

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(RootDirectory))
                {
                    Directory.Delete(RootDirectory, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static string CreateDummyExecutable(string directory)
        {
            if (OperatingSystem.IsWindows())
            {
                string cmdPath = Path.Combine(directory, "fake-cli.cmd");
                File.WriteAllText(cmdPath, "@echo off\r\n");
                return cmdPath;
            }

            string exePath = Path.Combine(directory, "fake-cli");
            File.WriteAllText(exePath, "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(
                exePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return exePath;
        }
    }
}
