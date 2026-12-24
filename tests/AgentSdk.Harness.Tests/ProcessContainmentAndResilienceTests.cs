using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Resilience;
using AgentSdk.Hosting.Processes.Rpc;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TUnit.Core.Enums;

namespace AgentSdk.Harness.Tests;

public sealed class ProcessContainmentAndResilienceTests
{
    private static readonly DateTimeOffset s_baseTime = new(2026, 12, 24, 4, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Breaker_Starts_Closed_Allows_Attempts_And_Ignores_NonFailure_Outcomes()
    {
        FakeTimeProvider clock = new(s_baseTime);
        SlidingWindowCrashLoopBreaker breaker = new(
            new CrashLoopBreakerOptions
            {
                MinimumThroughput = 2,
                FailureRateThreshold = 0.5,
                FastCrashTripCount = 1,
            },
            clock);

        await Assert.That(breaker.GetState("worker-a")).IsEqualTo(CircuitState.Closed);

        for (int i = 0; i < 4; i++)
        {
            bool acquired = breaker.TryAcquireAttempt("worker-a", out CircuitLease? lease, out DateTimeOffset? retryAfter);
            await Assert.That(acquired).IsTrue();
            await Assert.That(lease).IsNotNull();
            await Assert.That(lease!.IsHalfOpenProbe).IsFalse();
            await Assert.That(retryAfter).IsNull();

            breaker.RecordOutcome(lease, succeeded: false, isFastCrash: true, countsAsFailure: false);
        }

        await Assert.That(breaker.GetState("worker-a")).IsEqualTo(CircuitState.Closed);
    }

    [Test]
    public async Task Breaker_Fast_Crash_Streak_Trips_Open_At_FastCrashTripCount()
    {
        FakeTimeProvider clock = new(s_baseTime);
        SlidingWindowCrashLoopBreaker breaker = new(
            new CrashLoopBreakerOptions
            {
                MinimumThroughput = 10,
                FailureRateThreshold = 0.9,
                FastCrashTripCount = 2,
                InitialCooldown = TimeSpan.FromSeconds(5),
            },
            clock);

        CircuitLease firstLease = AcquireRequired(breaker, "fast-crash");
        breaker.RecordOutcome(firstLease, succeeded: false, isFastCrash: true, countsAsFailure: true);
        await Assert.That(breaker.GetState("fast-crash")).IsEqualTo(CircuitState.Closed);

        CircuitLease secondLease = AcquireRequired(breaker, "fast-crash");
        breaker.RecordOutcome(secondLease, succeeded: false, isFastCrash: true, countsAsFailure: true);
        await Assert.That(breaker.GetState("fast-crash")).IsEqualTo(CircuitState.Open);

        bool blocked = breaker.TryAcquireAttempt("fast-crash", out CircuitLease? blockedLease, out DateTimeOffset? retryAfter);
        await Assert.That(blocked).IsFalse();
        await Assert.That(blockedLease).IsNull();
        await Assert.That(retryAfter).IsEqualTo(s_baseTime + TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Breaker_Sliding_Window_Trips_Open_At_MinimumThroughput_And_Threshold()
    {
        FakeTimeProvider clock = new(s_baseTime);
        SlidingWindowCrashLoopBreaker breaker = new(
            new CrashLoopBreakerOptions
            {
                SlidingWindow = TimeSpan.FromSeconds(30),
                MinimumThroughput = 4,
                FailureRateThreshold = 0.5,
                FastCrashTripCount = 10,
            },
            clock);

        breaker.RecordOutcome(AcquireRequired(breaker, "window-key"), succeeded: true, isFastCrash: false, countsAsFailure: false);
        breaker.RecordOutcome(AcquireRequired(breaker, "window-key"), succeeded: false, isFastCrash: false, countsAsFailure: true);
        breaker.RecordOutcome(AcquireRequired(breaker, "window-key"), succeeded: true, isFastCrash: false, countsAsFailure: false);
        await Assert.That(breaker.GetState("window-key")).IsEqualTo(CircuitState.Closed);

        breaker.RecordOutcome(AcquireRequired(breaker, "window-key"), succeeded: false, isFastCrash: false, countsAsFailure: true);
        await Assert.That(breaker.GetState("window-key")).IsEqualTo(CircuitState.Open);
    }

    [Test]
    public async Task Breaker_Exponential_Cooldown_Caps_At_MaxCooldown_And_Allows_Single_HalfOpen_Probe()
    {
        FakeTimeProvider clock = new(s_baseTime);
        SlidingWindowCrashLoopBreaker breaker = new(
            new CrashLoopBreakerOptions
            {
                FastCrashTripCount = 1,
                InitialCooldown = TimeSpan.FromSeconds(5),
                MaxCooldown = TimeSpan.FromSeconds(15),
                BackoffMultiplier = 2.0,
            },
            clock);

        // Trip 1 -> 5s cooldown.
        breaker.RecordOutcome(AcquireRequired(breaker, "probe-key"), succeeded: false, isFastCrash: true, countsAsFailure: true);
        await Assert.That(breaker.GetState("probe-key")).IsEqualTo(CircuitState.Open);

        clock.Advance(TimeSpan.FromSeconds(5));
        await Assert.That(breaker.GetState("probe-key")).IsEqualTo(CircuitState.HalfOpen);

        bool firstProbeOk = breaker.TryAcquireAttempt("probe-key", out CircuitLease? probe1, out _);
        bool secondProbeOk = breaker.TryAcquireAttempt("probe-key", out CircuitLease? probe2, out DateTimeOffset? secondRetry);
        await Assert.That(firstProbeOk).IsTrue();
        await Assert.That(probe1!.IsHalfOpenProbe).IsTrue();
        await Assert.That(secondProbeOk).IsFalse();
        await Assert.That(probe2).IsNull();
        await Assert.That(secondRetry).IsEqualTo(clock.GetUtcNow() + TimeSpan.FromSeconds(5));

        // Probe failure -> Trip 2 -> 10s cooldown.
        breaker.RecordOutcome(probe1, succeeded: false, isFastCrash: false, countsAsFailure: true);
        await Assert.That(breaker.GetState("probe-key")).IsEqualTo(CircuitState.Open);
        bool blockedDuring10s = breaker.TryAcquireAttempt("probe-key", out _, out DateTimeOffset? retry10);
        await Assert.That(blockedDuring10s).IsFalse();
        await Assert.That(retry10).IsEqualTo(clock.GetUtcNow() + TimeSpan.FromSeconds(10));

        // Trip 3 -> 20s clamped to MaxCooldown (15s).
        clock.Advance(TimeSpan.FromSeconds(10));
        CircuitLease probe3 = AcquireRequired(breaker, "probe-key");
        breaker.RecordOutcome(probe3, succeeded: false, isFastCrash: false, countsAsFailure: true);
        bool blockedDuringCap = breaker.TryAcquireAttempt("probe-key", out _, out DateTimeOffset? retryCap);
        await Assert.That(blockedDuringCap).IsFalse();
        await Assert.That(retryCap).IsEqualTo(clock.GetUtcNow() + TimeSpan.FromSeconds(15));

        // Probe success closes breaker and allows regular attempts again.
        clock.Advance(TimeSpan.FromSeconds(15));
        CircuitLease winningProbe = AcquireRequired(breaker, "probe-key");
        await Assert.That(winningProbe.IsHalfOpenProbe).IsTrue();
        breaker.RecordOutcome(winningProbe, succeeded: true, isFastCrash: false, countsAsFailure: false);
        await Assert.That(breaker.GetState("probe-key")).IsEqualTo(CircuitState.Closed);

        CircuitLease normalLease = AcquireRequired(breaker, "probe-key");
        await Assert.That(normalLease.IsHalfOpenProbe).IsFalse();
    }

    [Test]
    public async Task HostAdmissionController_Enforces_Concurrency_Cap_And_Releases_Slots()
    {
        FakeTimeProvider clock = new(s_baseTime);
        TimeSpan cacheInterval = TimeSpan.FromSeconds(7);
        HostAdmissionController controller = new(
            new HostAdmissionOptions
            {
                MaxConcurrentProcesses = 2,
                MaxMemoryLoadRatio = 1.0,
                MinFreeDiskBytes = 0,
                ProbeCacheInterval = cacheInterval,
            },
            clock);

        string workDir = Path.GetTempPath();
        AdmissionDecision first = await controller.TryAdmitProcessAsync(workDir, tempDirectory: null).ConfigureAwait(false);
        AdmissionDecision second = await controller.TryAdmitProcessAsync(workDir, tempDirectory: null).ConfigureAwait(false);
        AdmissionDecision third = await controller.TryAdmitProcessAsync(workDir, tempDirectory: null).ConfigureAwait(false);

        await Assert.That(first.Admitted).IsTrue();
        await Assert.That(second.Admitted).IsTrue();
        await Assert.That(third.Admitted).IsFalse();
        await Assert.That(third.RetryAfter).IsEqualTo(cacheInterval);
        await Assert.That(controller.ActiveProcessCount).IsEqualTo(2);

        controller.ReleaseProcessSlot();
        await Assert.That(controller.ActiveProcessCount).IsEqualTo(1);

        AdmissionDecision reAdmitted = await controller.TryAdmitProcessAsync(workDir, tempDirectory: null).ConfigureAwait(false);
        await Assert.That(reAdmitted.Admitted).IsTrue();
        await Assert.That(controller.ActiveProcessCount).IsEqualTo(2);
    }

    [Test]
    public async Task HostAdmissionController_Rejects_Insufficient_Disk_And_Caches_Probe_Interval()
    {
        FakeTimeProvider clock = new(s_baseTime);
        TimeSpan cacheInterval = TimeSpan.FromSeconds(30);
        HostAdmissionController controller = new(
            new HostAdmissionOptions
            {
                MaxConcurrentProcesses = 4,
                MaxMemoryLoadRatio = 1.0,
                MinFreeDiskBytes = long.MaxValue,
                ProbeCacheInterval = cacheInterval,
            },
            clock);

        string workDir = Path.GetTempPath();
        AdmissionDecision initial = await controller.TryAdmitProcessAsync(workDir, workDir).ConfigureAwait(false);
        await Assert.That(initial.Admitted).IsFalse();
        await Assert.That(initial.RetryAfter).IsEqualTo(cacheInterval);
        await Assert.That(controller.ActiveProcessCount).IsEqualTo(0);

        clock.Advance(TimeSpan.FromSeconds(10));
        AdmissionDecision cached = await controller.TryAdmitProcessAsync(workDir, workDir).ConfigureAwait(false);
        await Assert.That(cached.Admitted).IsFalse();
        await Assert.That(cached.RejectionReason).IsEqualTo(initial.RejectionReason);
        await Assert.That(cached.RetryAfter).IsEqualTo(cacheInterval);

        clock.Advance(TimeSpan.FromSeconds(25));
        AdmissionDecision refreshed = await controller.TryAdmitProcessAsync(workDir, workDir).ConfigureAwait(false);
        await Assert.That(refreshed.Admitted).IsFalse();
        await Assert.That(refreshed.RetryAfter).IsEqualTo(cacheInterval);
    }

    [Test]
    public async Task JsonRpcConnection_Rejects_Request_Exceeding_MaxPendingRequests()
    {
        RecordingLineWriter writer = new();
        using JsonRpcConnection rpc = new(writer, maxPendingRequests: 2);

        Task<JsonElement> req1 = rpc.SendRequestAsync("op/one");
        Task<JsonElement> req2 = rpc.SendRequestAsync("op/two");
        await Assert.That(rpc.PendingRequestCount).IsEqualTo(2);

        await Assert.That(async () => await rpc.SendRequestAsync("op/three").ConfigureAwait(false))
            .Throws<AgentProtocolException>();
        await Assert.That(rpc.PendingRequestCount).IsEqualTo(2);

        long firstId = ReadRequestId(writer.Frames[0]);
        await rpc.ProcessInboundLineAsync(
            Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{firstId}},"result":{"ok":true} }"""))
            .ConfigureAwait(false);
        await req1.ConfigureAwait(false);
        await Assert.That(rpc.PendingRequestCount).IsEqualTo(1);

        Task<JsonElement> req3 = rpc.SendRequestAsync("op/three");
        await Assert.That(rpc.PendingRequestCount).IsEqualTo(2);

        rpc.FailAllPending(new IOException("closing"));
        try
        {
            await req2.ConfigureAwait(false);
        }
        catch (IOException)
        {
        }

        try
        {
            await req3.ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
    }

    [Test]
    public async Task JsonRpcConnection_Times_Out_Unanswered_Request_And_Cleans_Up_Pending()
    {
        RecordingLineWriter writer = new();
        using JsonRpcConnection rpc = new(writer, defaultRequestTimeout: TimeSpan.FromMilliseconds(50));
        using CancellationTokenSource callerCts = new();

        TimeoutException? thrown = null;
        try
        {
            await rpc.SendRequestAsync("peer/hang", ct: callerCts.Token).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            thrown = ex;
        }

        await Assert.That(thrown).IsNotNull();
        await Assert.That(callerCts.IsCancellationRequested).IsFalse();
        await Assert.That(rpc.PendingRequestCount).IsEqualTo(0);
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHandle_Caps_Oversized_Stderr_Line_Cleanly()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            const string script =
                """
                i=0
                while [ "$i" -lt 256 ]; do
                  printf 'x' >&2
                  i=$((i + 1))
                done
                printf '\n' >&2
                printf 'after-oversized\n'
                """;

            AgentLaunchPlan plan = CreateShellPlan(
                tempRoot,
                script,
                new ProcessContainmentPolicy
                {
                    Limits = new ProcessResourceLimits { MaxStderrLineChars = 64 },
                });

            LocalProcessHost host = new();
            IProcessHandle handle = await host
                .LaunchAsync(new ProcessLaunchRequest(new SessionId("oversized-stderr"), AgentEpoch: 1, plan))
                .ConfigureAwait(false);

            await using (handle.ConfigureAwait(false))
            {
                List<string> stdout = await ReadAllStdoutAsync(handle).ConfigureAwait(false);
                ProcessExitInfo exitInfo = await handle.WaitForExitAsync().ConfigureAwait(false);

                await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
                await Assert.That(exitInfo.Reason).IsEqualTo(ProcessExitReason.Normal);
                await Assert.That(stdout).Contains("after-oversized");
                await Assert.That(exitInfo.StderrTail).Contains("stderr line exceeded maximum length", StringComparison.Ordinal);
            }
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHandle_Interrupt_With_Trapped_Clean_Exit_Stays_Normal()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            const string script =
                """
                child=''
                trap 'if [ -n "$child" ]; then kill "$child" 2>/dev/null || true; fi; exit 0' INT
                printf 'READY\n'
                sleep 30 &
                child=$!
                wait "$child"
                """;

            AgentLaunchPlan plan = CreateShellPlan(tempRoot, script);
            LocalProcessHost host = new();
            IProcessHandle handle = await host
                .LaunchAsync(new ProcessLaunchRequest(new SessionId("sigint-normal"), AgentEpoch: 1, plan))
                .ConfigureAwait(false);

            await using (handle.ConfigureAwait(false))
            {
                string? firstLine = await ReadFirstStdoutLineAsync(handle).ConfigureAwait(false);
                await Assert.That(firstLine).IsEqualTo("READY");

                await handle.SignalAsync(ProcessSignal.Interrupt).ConfigureAwait(false);
                ProcessExitInfo exitInfo = await handle.WaitForExitAsync().ConfigureAwait(false);

                await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
                await Assert.That(exitInfo.Reason).IsEqualTo(ProcessExitReason.Normal);
            }
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHandle_Updates_LastIoActivityUtc_On_Stdout_And_Stderr()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            FakeTimeProvider clock = new(s_baseTime);
            const string script =
                """
                printf 'out-1\n'
                IFS= read -r _
                printf 'err-1\n' >&2
                """;

            AgentLaunchPlan plan = CreateShellPlan(
                tempRoot,
                script,
                new ProcessContainmentPolicy { GracefulShutdownTimeout = TimeSpan.Zero });

            LocalProcessHost host = new(clock);
            IProcessHandle handle = await host
                .LaunchAsync(new ProcessLaunchRequest(new SessionId("io-activity"), AgentEpoch: 1, plan))
                .ConfigureAwait(false);

            await using (handle.ConfigureAwait(false))
            {
                string? outLine = await ReadFirstStdoutLineAsync(handle).ConfigureAwait(false);
                await Assert.That(outLine).IsEqualTo("out-1");
                await Assert.That(handle.LastIoActivityUtc).IsEqualTo(s_baseTime);

                clock.Advance(TimeSpan.FromSeconds(5));
                await handle.WriteLineAsync("go"u8.ToArray()).ConfigureAwait(false);

                string? errLine = await ReadFirstStderrLineAsync(handle).ConfigureAwait(false);
                await Assert.That(errLine).IsEqualTo("err-1");
                await Assert.That(handle.LastIoActivityUtc).IsEqualTo(s_baseTime + TimeSpan.FromSeconds(5));

                ProcessExitInfo exitInfo = await handle.WaitForExitAsync().ConfigureAwait(false);
                await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
            }
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHandle_Redacts_Secrets_From_StderrTail()
    {
        string tempRoot = CreateTempDirectory();
        string syntheticApiKey = string.Concat("sk-", "fakeUnitTestKey", "0123456789");
        string syntheticBearer = string.Concat("fake.synthetic.", "bearer.token");

        try
        {
            AgentLaunchPlan plan = CreateShellPlan(
                tempRoot,
                $"printf 'api=%s auth=Bearer %s\\n' '{syntheticApiKey}' '{syntheticBearer}' >&2; exit 1");

            LocalProcessHost host = new();
            IProcessHandle handle = await host
                .LaunchAsync(new ProcessLaunchRequest(new SessionId("redact-stderr"), AgentEpoch: 1, plan))
                .ConfigureAwait(false);

            await using (handle.ConfigureAwait(false))
            {
                ProcessExitInfo exitInfo = await handle.WaitForExitAsync().ConfigureAwait(false);
                await Assert.That(exitInfo.ExitCode).IsEqualTo(1);
                await Assert.That(exitInfo.StderrTail).Contains("[REDACTED]", StringComparison.Ordinal);
                await Assert.That(exitInfo.StderrTail).DoesNotContain(syntheticApiKey, StringComparison.Ordinal);
                await Assert.That(exitInfo.StderrTail).DoesNotContain(syntheticBearer, StringComparison.Ordinal);
            }
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

#if NET11_0_OR_GREATER
    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHost_Delivers_Unix_FileDescriptor_Credential_Without_Secrets_Directory()
    {
        string tempRoot = CreateTempDirectory();
        string secretValue = $"fd-secret-{Guid.NewGuid():N}";

        try
        {
            const string script =
                """
                printf 'FD=%s\n' "$TEST_SECRET_FILE_DESCRIPTOR"
                printf 'VALUE=%s\n' "$(cat "/dev/fd/$TEST_SECRET_FILE_DESCRIPTOR")"
                """;

            AgentLaunchPlan plan = CreateShellPlan(
                tempRoot,
                script,
                credentials:
                [
                    new CredentialBinding(
                        Name: "fd-token",
                        TargetEnvVar: "TEST_SECRET_FILE_DESCRIPTOR",
                        Mode: CredentialDeliveryMode.FileDescriptor,
                        SecretBytes: Encoding.UTF8.GetBytes(secretValue)),
                ]);

            LocalProcessHost host = new();
            IProcessHandle handle = await host
                .LaunchAsync(new ProcessLaunchRequest(new SessionId("fd-credential"), AgentEpoch: 1, plan))
                .ConfigureAwait(false);

            await using (handle.ConfigureAwait(false))
            {
                Dictionary<string, string> output = ParseKeyValues(await ReadAllStdoutAsync(handle).ConfigureAwait(false));
                ProcessExitInfo exitInfo = await handle.WaitForExitAsync().ConfigureAwait(false);

                await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
                await Assert.That(int.TryParse(output.GetValueOrDefault("FD"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fd)).IsTrue();
                await Assert.That(fd).IsGreaterThanOrEqualTo(0);
                await Assert.That(output.GetValueOrDefault("VALUE")).IsEqualTo(secretValue);
                await Assert.That(Directory.Exists(Path.Combine(tempRoot, ".secrets"))).IsFalse();
            }
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }
#endif

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHandle_Dispose_Kills_Child_And_Background_Grandchild()
    {
        string tempRoot = CreateTempDirectory();
        int grandchildPid = 0;

        try
        {
            const string script =
                """
                sleep 30 &
                gc=$!
                printf 'GRANDCHILD_PID=%s\n' "$gc"
                wait "$gc"
                """;

            AgentLaunchPlan plan = CreateShellPlan(
                tempRoot,
                script,
                new ProcessContainmentPolicy { GracefulShutdownTimeout = TimeSpan.FromMilliseconds(200) });

            LocalProcessHost host = new();
            IProcessHandle handle = await host
                .LaunchAsync(new ProcessLaunchRequest(new SessionId("tree-kill"), AgentEpoch: 1, plan))
                .ConfigureAwait(false);

            string? pidLine = await ReadFirstStdoutLineAsync(handle).ConfigureAwait(false);
            await Assert.That(pidLine).IsNotNull();
            grandchildPid = int.Parse(pidLine!["GRANDCHILD_PID=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture);
            await Assert.That(IsProcessAlive(grandchildPid)).IsTrue();

            await handle.DisposeAsync().ConfigureAwait(false);
            bool exited = await WaitForProcessExitAsync(grandchildPid, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await Assert.That(exited).IsTrue();
        }
        finally
        {
            TryKillProcessQuietly(grandchildPid);
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHost_Refuses_Symlink_Secrets_Directory()
    {
        string tempRoot = CreateTempDirectory();
        string redirectTarget = CreateTempDirectory();

        try
        {
            string secretsSymlink = Path.Combine(tempRoot, ".secrets");
            Directory.CreateSymbolicLink(secretsSymlink, redirectTarget);

            AgentLaunchPlan plan = CreateShellPlan(
                tempRoot,
                "exit 0",
                credentials:
                [
                    new CredentialBinding(
                        Name: "api-key",
                        TargetEnvVar: "TEST_SECRET_FILE",
                        Mode: CredentialDeliveryMode.RestrictedFile,
                        SecretBytes: Encoding.UTF8.GetBytes($"symlink-test-{Guid.NewGuid():N}")),
                ]);

            LocalProcessHost host = new();
            await Assert.That(async () =>
                await host.LaunchAsync(new ProcessLaunchRequest(new SessionId("symlink-secrets"), AgentEpoch: 1, plan))
                    .ConfigureAwait(false))
                .Throws<UnauthorizedAccessException>();
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
            DeleteDirectoryQuietly(redirectTarget);
        }
    }

    [Test]
    public async Task Diagnostics_CircuitBreakerTransitions_Emits_Bounded_Tags_Without_Session_Or_Pid()
    {
        string breakerKey = $"metrics-breaker-{Guid.NewGuid():N}";
        List<Dictionary<string, object?>> captured = [];
        Lock gate = new();

        using MeterListener listener = CreateBreakerTransitionListener(breakerKey, captured, gate);
        listener.Start();

        FakeTimeProvider clock = new(s_baseTime);
        SlidingWindowCrashLoopBreaker breaker = new(
            new CrashLoopBreakerOptions
            {
                FastCrashTripCount = 1,
                InitialCooldown = TimeSpan.FromSeconds(5),
            },
            clock);

        breaker.RecordOutcome(AcquireRequired(breaker, breakerKey), succeeded: false, isFastCrash: true, countsAsFailure: true);
        clock.Advance(TimeSpan.FromSeconds(5));
        CircuitLease probe = AcquireRequired(breaker, breakerKey);
        breaker.RecordOutcome(probe, succeeded: true, isFastCrash: false, countsAsFailure: false);

        List<Dictionary<string, object?>> snapshot;
        lock (gate)
        {
            snapshot = [.. captured];
        }

        await Assert.That(snapshot.Count).IsEqualTo(3);
        foreach (Dictionary<string, object?> tags in snapshot)
        {
            await Assert.That(tags.ContainsKey(AgentSdkDiagnostics.CircuitBreakerNameTag)).IsTrue();
            await Assert.That(tags[AgentSdkDiagnostics.CircuitBreakerNameTag]).IsEqualTo(breakerKey);
            await Assert.That(tags.ContainsKey(AgentSdkDiagnostics.CircuitBreakerStateTag)).IsTrue();
            await Assert.That(tags.ContainsKey("SessionId")).IsFalse();
            await Assert.That(tags.ContainsKey(AgentSdkDiagnostics.ConversationIdTag)).IsFalse();
            await Assert.That(tags.ContainsKey(AgentSdkDiagnostics.ProcessPidTag)).IsFalse();
        }

        List<string?> states = [.. snapshot.Select(t => t[AgentSdkDiagnostics.CircuitBreakerStateTag]?.ToString())];
        await Assert.That(states).Contains(nameof(CircuitState.Open));
        await Assert.That(states).Contains(nameof(CircuitState.HalfOpen));
        await Assert.That(states).Contains(nameof(CircuitState.Closed));
    }

    private static MeterListener CreateBreakerTransitionListener(
        string breakerKey,
        List<Dictionary<string, object?>> captured,
        Lock gate)
    {
        MeterListener listener = new()
        {
            InstrumentPublished = (instrument, activeListener) =>
            {
                if (string.Equals(instrument.Meter.Name, AgentSdkDiagnostics.InstrumentationName, StringComparison.Ordinal)
                    && string.Equals(instrument.Name, AgentSdkDiagnostics.CircuitBreakerTransitionsMetricName, StringComparison.Ordinal))
                {
                    activeListener.EnableMeasurementEvents(instrument);
                }
            },
        };

        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            Dictionary<string, object?> map = new(StringComparer.Ordinal);
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                map[tag.Key] = tag.Value;
            }

            if (map.TryGetValue(AgentSdkDiagnostics.CircuitBreakerNameTag, out object? name)
                && string.Equals(name?.ToString(), breakerKey, StringComparison.Ordinal))
            {
                lock (gate)
                {
                    captured.Add(map);
                }
            }
        });

        return listener;
    }

    private static CircuitLease AcquireRequired(SlidingWindowCrashLoopBreaker breaker, string key)
    {
        if (!breaker.TryAcquireAttempt(key, out CircuitLease? lease, out _) || lease is null)
        {
            throw new InvalidOperationException($"Expected breaker '{key}' to allow attempt.");
        }

        return lease;
    }

    private static AgentLaunchPlan CreateShellPlan(
        string tempRoot,
        string script,
        ProcessContainmentPolicy? containment = null,
        IReadOnlyList<CredentialBinding>? credentials = null)
    {
        return new AgentLaunchPlan
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-c", script],
            WorkingDirectory = tempRoot,
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
                ["TMPDIR"] = tempRoot,
            },
            Containment = containment,
            Credentials = credentials ?? [],
        };
    }

    private static async Task<List<string>> ReadAllStdoutAsync(IProcessHandle handle)
    {
        List<string> lines = [];
        await foreach (TimestampedLine line in handle.ReadLinesAsync().ConfigureAwait(false))
        {
            lines.Add(Encoding.UTF8.GetString(line.Payload.Span));
        }

        return lines;
    }

    private static async Task<string?> ReadFirstStdoutLineAsync(IProcessHandle handle)
    {
        await foreach (TimestampedLine line in handle.ReadLinesAsync().ConfigureAwait(false))
        {
            return Encoding.UTF8.GetString(line.Payload.Span);
        }

        return null;
    }

    private static async Task<string?> ReadFirstStderrLineAsync(IProcessHandle handle)
    {
        await foreach (string line in handle.ReadStderrAsync().ConfigureAwait(false))
        {
            return line;
        }

        return null;
    }

    private static Dictionary<string, string> ParseKeyValues(IEnumerable<string> lines)
    {
        Dictionary<string, string> output = new(StringComparer.Ordinal);
        foreach (string text in lines)
        {
            int eq = text.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                output[text[..eq]] = text[(eq + 1)..];
            }
        }

        return output;
    }

    private static long ReadRequestId(ReadOnlyMemory<byte> frame)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        return doc.RootElement.GetProperty("id").GetInt64();
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        long startTimestamp = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(startTimestamp) < timeout)
        {
            if (!IsProcessAlive(pid))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
        }

        return !IsProcessAlive(pid);
    }

    private static void TryKillProcessQuietly(int pid)
    {
        if (pid <= 0)
        {
            return;
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-resilience-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class RecordingLineWriter : ILineWriter
    {
        public List<ReadOnlyMemory<byte>> Frames { get; } = [];

        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default)
        {
            Frames.Add(line.ToArray());
            return ValueTask.CompletedTask;
        }
    }
}
