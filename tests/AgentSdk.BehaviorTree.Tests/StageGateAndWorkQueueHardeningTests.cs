using System.Text;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.StageGates;
using AgentSdk.WorkQueue;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.BehaviorTree.Tests;

public sealed class StageGateAndWorkQueueHardeningTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 24, 4, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task CommandStageGate_Enforces_Timeout_And_Returns_FailedRetryable()
    {
        FakeTimeProvider time = new(BaseTime);
        FakeProcessHost processHost = new(time);
        processHost.EnqueueScript(new FakeProcessSessionScript
        {
            ExitAfterInitialOutput = false,
            CompleteOnSignal = true,
        });

        CommandStageGate gate = new(
            "slow-build",
            processHost,
            "dotnet",
            ["build"],
            timeProvider: time,
            timeout: TimeSpan.FromSeconds(5));

        Task<GateVerdict> evalTask = gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace/repo",
            SessionId = new SessionId("sess-gate-timeout"),
        });

        await WaitUntilAsync(() => processHost.LaunchRequests.Count == 1, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        time.Advance(TimeSpan.FromSeconds(6));

        GateVerdict verdict = await evalTask.ConfigureAwait(false);
        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(verdict.Findings.Any(static f => string.Equals(f.Check, "command.timeout", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task CommandStageGate_Redacts_Secrets_In_Findings_And_StderrTail()
    {
        FakeTimeProvider time = new(BaseTime);
        FakeProcessHost processHost = new(time);
        string fakeToken = "sk-" + new string('z', 24);
        string fakePat = "github_pat_" + new string('p', 24);

        processHost.EnqueueScript(new FakeProcessSessionScript
        {
            ExitCode = 1,
            ExitReason = ProcessExitReason.NonZeroExit,
            ExitAfterInitialOutput = true,
            InitialStdoutLines =
            [
                FakeProcessSessionScript.Utf8($"src/Auth.cs(10,1): error CS9999: leaked {fakeToken}"),
            ],
            StderrTail = $"auth failed with {fakePat}",
        });

        CommandStageGate gate = new("sec-build", processHost, "dotnet", ["build"], timeProvider: time);
        GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace/repo",
            SessionId = new SessionId("sess-gate-redact"),
        }).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        string allMessages = string.Join('\n', verdict.Findings.Select(static f => f.Message));
        await Assert.That(allMessages).DoesNotContain(fakeToken, StringComparison.Ordinal);
        await Assert.That(allMessages).Contains("[REDACTED]", StringComparison.Ordinal);

        IReadOnlyList<GateFinding> parsed = CommandStageGate.ParseDiagnostics($"src/A.cs(1,1): warning W01: token {fakePat}");
        await Assert.That(parsed.Count).IsEqualTo(1);
        await Assert.That(parsed[0].Message).DoesNotContain(fakePat, StringComparison.Ordinal);
    }

    [Test]
    public async Task DiffRatchetStageGate_Catches_Expanded_Secrets_And_Quoted_Git_Paths()
    {
        string ghPat = "github_pat_" + new string('x', 24);
        string aiza = "AIza" + new string('y', 24);
        string xoxb = "xoxb-" + new string('7', 20);
        string pgUrl = "postgres://" + "alice:supersecret" + "@db.example.com/prod";

        string diff = string.Join('\n',
            "diff --git \"a/docs/my secrets.cs\" \"b/docs/my secrets.cs\"",
            "--- \"a/docs/my secrets.cs\"",
            "+++ \"b/docs/my secrets.cs\"",
            "@@ -1,0 +1,4 @@",
            $"+var a = \"{ghPat}\";",
            $"+var b = \"{aiza}\";",
            $"+var c = \"{xoxb}\";",
            $"+var d = \"{pgUrl}\";");

        DiffRatchetStageGate gate = new();
        GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = string.Empty,
            CandidateDiffText = diff,
        }).ConfigureAwait(false);

        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(verdict.Findings.Count).IsEqualTo(4);
        await Assert.That(verdict.Findings.All(static f => string.Equals(f.Check, "diff.secret_token", StringComparison.Ordinal))).IsTrue();
        await Assert.That(verdict.Findings.All(static f => string.Equals(f.Path, "docs/my secrets.cs", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task DiffRatchetStageGate_Enforces_MaxDiffBytes_And_Refuses_Symlinks()
    {
        DiffRatchetStageGate cappedGate = new(maxDiffBytes: 64);
        string bigDiff = new('a', 128);
        GateVerdict capVerdict = await cappedGate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = string.Empty,
            CandidateDiffText = bigDiff,
        }).ConfigureAwait(false);

        await Assert.That(capVerdict.Status).IsEqualTo(GateStatus.FailedRetryable);
        await Assert.That(capVerdict.Findings.Any(static f => string.Equals(f.Check, "diff.too_large", StringComparison.Ordinal))).IsTrue();

        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string root = CreateTempDirectory("diff-sym");
        try
        {
            string realFile = Path.Combine(root, "real.txt");
            await File.WriteAllTextAsync(realFile, "ok", Encoding.UTF8).ConfigureAwait(false);
            File.CreateSymbolicLink(Path.Combine(root, "link.txt"), realFile);

            DiffRatchetStageGate symlinkGate = new();
            GateVerdict symVerdict = await symlinkGate.EvaluateAsync(new StageGateContext
            {
                WorkingDirectory = root,
                ChangedPaths = ["link.txt"],
            }).ConfigureAwait(false);

            await Assert.That(symVerdict.Status).IsEqualTo(GateStatus.FailedTerminal);
            await Assert.That(symVerdict.Findings.Any(static f => string.Equals(f.Check, "diff.unsafe_file_type", StringComparison.Ordinal))).IsTrue();
        }
        finally
        {
            DeleteDirectorySafe(root);
        }
    }

    [Test]
    public async Task InMemoryWorkQueue_Enforces_MaxQueueDepth_And_Caps_AckProgress_Lease_Duration()
    {
        FakeTimeProvider time = new(BaseTime);
        using InMemoryWorkQueue queue = new(time, options: new InMemoryWorkQueueOptions
        {
            MaxQueueDepth = 1,
            MaxLeaseDuration = TimeSpan.FromSeconds(25),
            ReaperInterval = Timeout.InfiniteTimeSpan,
        });

        WorkerCapabilityAdvertisement worker = CreateWorker("w-1", time.GetUtcNow().AddMinutes(5));
        await queue.EnqueueAsync(CreateItem("item-1", ackWait: TimeSpan.FromSeconds(10))).ConfigureAwait(false);

        await Assert.That(() => queue.EnqueueAsync(CreateItem("item-2", ackWait: TimeSpan.FromSeconds(10))))
            .Throws<InvalidOperationException>();

        WorkLease? lease = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(lease).IsNotNull();

        time.Advance(TimeSpan.FromSeconds(5));
        bool extended = await queue.AckProgressAsync(lease!.LeaseId, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        await Assert.That(extended).IsTrue();

        time.Advance(TimeSpan.FromSeconds(20));
        bool expiredExtension = await queue.AckProgressAsync(lease.LeaseId, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        await Assert.That(expiredExtension).IsFalse();
    }

    [Test]
    public async Task InMemoryWorkQueue_Applies_Exponential_Backoff_On_Nack()
    {
        FakeTimeProvider time = new(BaseTime);
        using InMemoryWorkQueue queue = new(time, options: new InMemoryWorkQueueOptions
        {
            BaseRedeliveryBackoff = TimeSpan.FromSeconds(2),
            MaxRedeliveryBackoff = TimeSpan.FromSeconds(10),
            ReaperInterval = Timeout.InfiniteTimeSpan,
        });

        await queue.EnqueueAsync(CreateItem("item-backoff", maxDeliver: 4)).ConfigureAwait(false);
        WorkerCapabilityAdvertisement worker = CreateWorker("w-b", time.GetUtcNow().AddMinutes(5));

        WorkLease? first = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(first).IsNotNull();
        await queue.NackAsync(first!.LeaseId, "retry-1").ConfigureAwait(false);

        await Assert.That(await queue.TryDequeueAsync(worker).ConfigureAwait(false)).IsNull();
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(await queue.TryDequeueAsync(worker).ConfigureAwait(false)).IsNull();
        time.Advance(TimeSpan.FromSeconds(1));

        WorkLease? second = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(second).IsNotNull();
        await Assert.That(second!.DeliveryAttempt).IsEqualTo(2);
        await queue.NackAsync(second.LeaseId, "retry-2").ConfigureAwait(false);

        time.Advance(TimeSpan.FromSeconds(3));
        await Assert.That(await queue.TryDequeueAsync(worker).ConfigureAwait(false)).IsNull();
        time.Advance(TimeSpan.FromSeconds(1));

        WorkLease? third = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(third).IsNotNull();
        await Assert.That(third!.DeliveryAttempt).IsEqualTo(3);
    }

    [Test]
    public async Task InMemoryWorkQueue_Periodic_Reaper_DeadLetters_Expired_Lease_Via_FakeTimeProvider()
    {
        FakeTimeProvider time = new(BaseTime);
        List<DeadLetterAdvisory> advisories = [];
        using InMemoryWorkQueue queue = new(
            time,
            onDeadLetter: advisory => advisories.Add(advisory),
            options: new InMemoryWorkQueueOptions
            {
                ReaperInterval = TimeSpan.FromSeconds(5),
            });

        await queue.EnqueueAsync(CreateItem("item-reap", maxDeliver: 1, ackWait: TimeSpan.FromSeconds(8))).ConfigureAwait(false);
        WorkerCapabilityAdvertisement worker = CreateWorker("w-r", time.GetUtcNow().AddMinutes(5));
        WorkLease? lease = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(lease).IsNotNull();

        time.Advance(TimeSpan.FromSeconds(10));
        await Assert.That(advisories.Count).IsEqualTo(1);
        await Assert.That(advisories[0].Item.Id).IsEqualTo("item-reap");
    }

    [Test]
    public async Task InMemoryWorkQueue_Gates_Dequeue_With_AdmissionController_And_Releases_On_Ack()
    {
        FakeTimeProvider time = new(BaseTime);
        SingleSlotAdmissionController admission = new();
        using InMemoryWorkQueue queue = new(time, options: new InMemoryWorkQueueOptions
        {
            AdmissionController = admission,
            ReaperInterval = Timeout.InfiniteTimeSpan,
        });

        await queue.EnqueueAsync(CreateItem("item-a")).ConfigureAwait(false);
        await queue.EnqueueAsync(CreateItem("item-b")).ConfigureAwait(false);
        WorkerCapabilityAdvertisement worker = CreateWorker("w-adm", time.GetUtcNow().AddMinutes(5), maxConcurrency: 2);

        WorkLease? first = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(first).IsNotNull();
        await Assert.That(admission.ActiveSlots).IsEqualTo(1);

        WorkLease? denied = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(denied).IsNull();

        bool acked = await queue.AckAsync(first!.LeaseId, new WorkResult(first.Item.Id, first.Item.IdempotencyKey, Succeeded: true))
            .ConfigureAwait(false);
        await Assert.That(acked).IsTrue();
        await Assert.That(admission.ActiveSlots).IsEqualTo(0);

        WorkLease? second = await queue.TryDequeueAsync(worker).ConfigureAwait(false);
        await Assert.That(second).IsNotNull();
        await Assert.That(admission.ActiveSlots).IsEqualTo(1);
    }

    private sealed class SingleSlotAdmissionController : IHostAdmissionController
    {
        private int _active;

        public int ActiveSlots => Volatile.Read(ref _active);

        public ValueTask<AdmissionDecision> TryAdmitProcessAsync(
            string workingDirectory,
            string? tempDirectory,
            CancellationToken ct = default)
        {
            if (Interlocked.CompareExchange(ref _active, 1, 0) == 0)
            {
                return ValueTask.FromResult(AdmissionDecision.Allow);
            }

            return ValueTask.FromResult(AdmissionDecision.Deny("No capacity."));
        }

        public void ReleaseProcessSlot()
        {
            Interlocked.Exchange(ref _active, 0);
        }
    }

    private static WorkItem CreateItem(string id, int maxDeliver = 3, TimeSpan? ackWait = null) => new()
    {
        Id = id,
        IdempotencyKey = $"idem-{id}",
        RootRunId = new RunId("run-wq-hardening"),
        PayloadType = "test",
        PayloadJson = "{}",
        MaxDeliver = maxDeliver,
        AckWait = ackWait ?? TimeSpan.FromSeconds(30),
    };

    private static WorkerCapabilityAdvertisement CreateWorker(
        string id,
        DateTimeOffset heartbeatExpiresAtUtc,
        int maxConcurrency = 1) => new()
        {
            WorkerId = new WorkerId(id),
            MaxConcurrency = maxConcurrency,
            HeartbeatExpiresAtUtc = heartbeatExpiresAtUtc,
        };

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        using CancellationTokenSource cts = new(timeout);
        while (!predicate())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(10, cts.Token).ConfigureAwait(false);
        }
    }

    private static string CreateTempDirectory(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-{prefix}-{Guid.NewGuid():N}");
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
        }
    }
}
