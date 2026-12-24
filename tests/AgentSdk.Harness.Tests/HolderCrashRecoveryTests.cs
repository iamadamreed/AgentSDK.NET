using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Holder;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TUnit.Core.Enums;

namespace AgentSdk.Harness.Tests;

public sealed class HolderCrashRecoveryTests
{
    private const int JournalHeaderLength = 25;
    private static readonly byte[] s_partialTrailingBytes = [0x41, 0x47, 0x4A, 0x46, 0x01, 0x00, 0x00];
    private static readonly byte[] s_normalExitJson = "{\"exitCode\":0,\"reason\":\"Normal\",\"stderrTail\":\"\"}"u8.ToArray();
    private static readonly byte[] s_nonZeroExitJson = "{\"exitCode\":7,\"reason\":\"NonZeroExit\",\"stderrTail\":\"boom\"}"u8.ToArray();

    [Test]
    public async Task Journal_Appends_Stdout_Stderr_Exit_And_Reads_Strictly_After_Line()
    {
        string tempDir = CreateTempDir();
        try
        {
            string journalPath = Path.Combine(tempDir, "journal.agjf");
            DateTimeOffset t0 = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

            using (HolderFrameJournal writer = HolderFrameJournal.OpenOrRecover(journalPath))
            {
                await writer.AppendAsync(HolderFrameKind.Stdout, 1, t0, "first"u8.ToArray()).ConfigureAwait(false);
                await writer.AppendAsync(HolderFrameKind.Stdout, 2, t0.AddSeconds(1), "second"u8.ToArray()).ConfigureAwait(false);
                await writer.AppendAsync(HolderFrameKind.Stdout, 2, t0.AddSeconds(1), "second-dup"u8.ToArray()).ConfigureAwait(false);
                await writer.AppendAsync(HolderFrameKind.Stdout, 3, t0.AddSeconds(2), "third"u8.ToArray()).ConfigureAwait(false);
                await writer.AppendAsync(HolderFrameKind.Stderr, 1, t0, "err-1"u8.ToArray()).ConfigureAwait(false);
                await writer.AppendAsync(HolderFrameKind.Stderr, 2, t0.AddSeconds(1), "err-2"u8.ToArray()).ConfigureAwait(false);
                await writer.AppendAsync(HolderFrameKind.Exit, 0, t0.AddSeconds(3), s_normalExitJson).ConfigureAwait(false);
            }

            using HolderFrameJournal reopened = HolderFrameJournal.OpenOrRecover(journalPath);
            await Assert.That(reopened.RecoveredTruncatedBytes).IsEqualTo(0L);
            await Assert.That(reopened.LastStdoutLine).IsEqualTo(3UL);
            await Assert.That(reopened.LastStderrLine).IsEqualTo(2UL);

            IReadOnlyList<HolderFrame> stdout = reopened.ReadFramesAfter(HolderFrameKind.Stdout, 1);
            await Assert.That(stdout.Count).IsEqualTo(2);
            await Assert.That(stdout[0].LineNumber).IsEqualTo(2UL);
            await Assert.That(Encoding.UTF8.GetString(stdout[0].Payload.Span)).IsEqualTo("second");
            await Assert.That(stdout[1].LineNumber).IsEqualTo(3UL);
            await Assert.That(Encoding.UTF8.GetString(stdout[1].Payload.Span)).IsEqualTo("third");

            IReadOnlyList<HolderFrame> stderr = reopened.ReadFramesAfter(HolderFrameKind.Stderr, 1);
            await Assert.That(stderr.Count).IsEqualTo(1);
            await Assert.That(stderr[0].LineNumber).IsEqualTo(2UL);
            await Assert.That(Encoding.UTF8.GetString(stderr[0].Payload.Span)).IsEqualTo("err-2");

            await Assert.That(reopened.ExitInfo).IsNotNull();
            await Assert.That(reopened.ExitInfo!.ExitCode).IsEqualTo(0);
            await Assert.That(reopened.ExitInfo.Reason).IsEqualTo(ProcessExitReason.Normal);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Test]
    public async Task Journal_Recovers_From_Trailing_Torn_Write_Preserving_Valid_Frames()
    {
        string tempDir = CreateTempDir();
        try
        {
            string journalPath = Path.Combine(tempDir, "torn.agjf");
            DateTimeOffset t0 = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

            using (HolderFrameJournal writer = HolderFrameJournal.OpenOrRecover(journalPath))
            {
                await writer.AppendAsync(HolderFrameKind.Stdout, 1, t0, "one"u8.ToArray()).ConfigureAwait(false);
                await writer.AppendAsync(HolderFrameKind.Stdout, 2, t0.AddSeconds(1), "two"u8.ToArray()).ConfigureAwait(false);
            }

            FileStream appendStream = new(journalPath, FileMode.Append, FileAccess.Write, FileShare.None);
            await using (appendStream.ConfigureAwait(false))
            {
                await appendStream.WriteAsync(s_partialTrailingBytes).ConfigureAwait(false);
            }

            using HolderFrameJournal recovered = HolderFrameJournal.OpenOrRecover(journalPath);
            await Assert.That(recovered.RecoveredTruncatedBytes).IsEqualTo((long)s_partialTrailingBytes.Length);
            await Assert.That(recovered.LastStdoutLine).IsEqualTo(2UL);

            IReadOnlyList<HolderFrame> frames = recovered.ReadFramesAfter(HolderFrameKind.Stdout, 0);
            await Assert.That(frames.Count).IsEqualTo(2);
            await Assert.That(Encoding.UTF8.GetString(frames[0].Payload.Span)).IsEqualTo("one");
            await Assert.That(Encoding.UTF8.GetString(frames[1].Payload.Span)).IsEqualTo("two");
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Test]
    public async Task Journal_Recovers_From_Crc32_Payload_Corruption_Truncating_Bad_Frame()
    {
        string tempDir = CreateTempDir();
        try
        {
            string journalPath = Path.Combine(tempDir, "corrupt.agjf");
            DateTimeOffset t0 = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
            long firstFrameLength;

            using (HolderFrameJournal writer = HolderFrameJournal.OpenOrRecover(journalPath))
            {
                await writer.AppendAsync(HolderFrameKind.Stdout, 1, t0, "alpha"u8.ToArray()).ConfigureAwait(false);
            }

            firstFrameLength = new FileInfo(journalPath).Length;
            using (HolderFrameJournal writer = HolderFrameJournal.OpenOrRecover(journalPath))
            {
                await writer.AppendAsync(HolderFrameKind.Stdout, 2, t0.AddSeconds(1), "bravo"u8.ToArray()).ConfigureAwait(false);
            }

            byte[] bytes = await File.ReadAllBytesAsync(journalPath).ConfigureAwait(false);
            bytes[firstFrameLength + JournalHeaderLength] ^= 0x01;
            await File.WriteAllBytesAsync(journalPath, bytes).ConfigureAwait(false);

            using HolderFrameJournal recovered = HolderFrameJournal.OpenOrRecover(journalPath);
            await Assert.That(recovered.RecoveredTruncatedBytes).IsEqualTo(bytes.Length - firstFrameLength);
            await Assert.That(recovered.LastStdoutLine).IsEqualTo(1UL);

            IReadOnlyList<HolderFrame> frames = recovered.ReadFramesAfter(HolderFrameKind.Stdout, 0);
            await Assert.That(frames.Count).IsEqualTo(1);
            await Assert.That(Encoding.UTF8.GetString(frames[0].Payload.Span)).IsEqualTo("alpha");
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Test]
    public async Task Journal_Enforces_MaxJournalBytes_On_NonExit_Frames_While_Persisting_Exit()
    {
        string tempDir = CreateTempDir();
        try
        {
            string journalPath = Path.Combine(tempDir, "capped.agjf");
            DateTimeOffset t0 = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
            const long maxBytes = 60L;

            using (HolderFrameJournal writer = HolderFrameJournal.OpenOrRecover(journalPath, maxBytes))
            {
                // Overhead is 29 bytes; "line-1" (6 bytes) => 35 bytes fits, second frame (35 bytes) exceeds 60 bytes.
                await writer.AppendAsync(HolderFrameKind.Stdout, 1, t0, "line-1"u8.ToArray()).ConfigureAwait(false);
                await writer.AppendAsync(HolderFrameKind.Stdout, 2, t0.AddSeconds(1), "line-2"u8.ToArray()).ConfigureAwait(false);
                await writer.AppendAsync(HolderFrameKind.Stderr, 1, t0.AddSeconds(1), "err-01"u8.ToArray()).ConfigureAwait(false);
                await writer.AppendAsync(HolderFrameKind.Exit, 0, t0.AddSeconds(2), s_nonZeroExitJson).ConfigureAwait(false);
            }

            using HolderFrameJournal reopened = HolderFrameJournal.OpenOrRecover(journalPath, maxBytes);
            await Assert.That(reopened.LastStdoutLine).IsEqualTo(1UL);
            await Assert.That(reopened.LastStderrLine).IsEqualTo(0UL);
            await Assert.That(reopened.ReadFramesAfter(HolderFrameKind.Stdout, 0).Count).IsEqualTo(1);
            await Assert.That(reopened.ExitInfo).IsNotNull();
            await Assert.That(reopened.ExitInfo!.ExitCode).IsEqualTo(7);
            await Assert.That(reopened.ExitInfo.Reason).IsEqualTo(ProcessExitReason.NonZeroExit);
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    [Test]
    public async Task ProcessIdentityInspector_Inspects_Current_Process_And_Guards_Against_Pid_Reuse()
    {
        ProcessIdentity? id = ProcessIdentityInspector.TryInspect(Environment.ProcessId);
        await Assert.That(id).IsNotNull();
        await Assert.That(id!.Value.ProcessId).IsEqualTo((long)Environment.ProcessId);
        await Assert.That(id.Value.StartTimeUtcTicks).IsGreaterThan(0L);
        await Assert.That(ProcessIdentityInspector.VerifyMatches(id.Value)).IsTrue();

        ProcessIdentity wrongStartTime = id.Value with { StartTimeUtcTicks = id.Value.StartTimeUtcTicks + 1 };
        await Assert.That(ProcessIdentityInspector.VerifyMatches(wrongStartTime)).IsFalse();
        await Assert.That(ProcessIdentityInspector.VerifyMatches(new ProcessIdentity(int.MaxValue - 1, 1))).IsFalse();
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    [NotInParallel("HolderTests")]
    public async Task Ipc_Detach_Reattach_Replays_Only_AfterLine_And_Rejects_Mismatched_Identity()
    {
        string stateRoot = CreateTempDir();
        string childDir = CreateTempDir();
        SessionId sessionId = new("detach-reattach");
        const ulong epoch = 1UL;
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
        HolderProcessHost host = new(CreateDefaultOptions(stateRoot));
        await using (host.ConfigureAwait(false))
        {
            try
            {
                string script = "echo line-1; echo line-2; while [ ! -f \"$TMPDIR/go\" ]; do sleep 0.05; done; "
                    + "echo line-3; echo line-4; while [ ! -f \"$TMPDIR/exit\" ]; do sleep 0.05; done; exit 0";
                ISupervisedProcessHandle initial = (ISupervisedProcessHandle)await host
                    .LaunchAsync(new ProcessLaunchRequest(sessionId, epoch, BuildShellPlan(childDir, script)), cts.Token)
                    .ConfigureAwait(false);

                ProcessIdentity expectedId = initial.Identity;
                List<string> firstLines = await ReadLineCountAsync(initial, 0, 2, cts.Token).ConfigureAwait(false);
                await Assert.That(string.Join(",", firstLines)).IsEqualTo("line-1,line-2");

                await initial.DetachAsync(cts.Token).ConfigureAwait(false);
                await initial.DisposeAsync().ConfigureAwait(false);

                ProcessIdentity badId = expectedId with { StartTimeUtcTicks = expectedId.StartTimeUtcTicks + 1 };
                ISupervisedProcessHandle? rejected = await host
                    .TryReattachAsync(new ProcessReattachRequest(sessionId, epoch, AfterLine: 2, badId), cts.Token)
                    .ConfigureAwait(false);
                await Assert.That(rejected).IsNull();

                await File.WriteAllBytesAsync(Path.Combine(childDir, "go"), Array.Empty<byte>(), cts.Token).ConfigureAwait(false);
                await VerifyReattachedReplayAsync(host, sessionId, epoch, expectedId, childDir, cts.Token).ConfigureAwait(false);
            }
            finally
            {
                _ = await host.ReapOrphanAsync(sessionId, epoch, CancellationToken.None).ConfigureAwait(false);
                TryDeleteDirectory(childDir);
                TryDeleteDirectory(stateRoot);
            }
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    [NotInParallel("HolderTests")]
    public async Task DeadMan_Lease_Expiry_Terminates_Child_Records_LeaseExpired_And_Deletes_Secrets()
    {
        string stateRoot = CreateTempDir();
        string childDir = CreateTempDir();
        SessionId sessionId = new("lease-expiry");
        const ulong epoch = 1UL;
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
        ProcessSupervisionOptions options = new()
        {
            StateRootDirectory = stateRoot,
            ParentLeaseTtl = TimeSpan.FromMilliseconds(700),
            LeaseRenewInterval = TimeSpan.FromSeconds(30),
        };

        HolderProcessHost host = new(options);
        ProcessIdentity childIdentity = default;
        try
        {
            CredentialBinding secret = new("api-key", "TEST_SECRET_FILE", CredentialDeliveryMode.RestrictedFile, "top-secret-value"u8.ToArray());
            AgentLaunchPlan plan = BuildShellPlan(childDir, "echo ready; sleep 60") with { Credentials = [secret] };
            ISupervisedProcessHandle handle = (ISupervisedProcessHandle)await host
                .LaunchAsync(new ProcessLaunchRequest(sessionId, epoch, plan), cts.Token)
                .ConfigureAwait(false);

            childIdentity = handle.Identity;
            List<string> readyLines = await ReadLineCountAsync(handle, 0, 1, cts.Token).ConfigureAwait(false);
            await Assert.That(readyLines[0]).IsEqualTo("ready");
            string secretsDir = Path.Combine(childDir, ".secrets");
            await Assert.That(Directory.Exists(secretsDir)).IsTrue();

            await handle.DetachAsync(cts.Token).ConfigureAwait(false);
            await handle.DisposeAsync().ConfigureAwait(false);

            string sessionDir = GetSessionStateDir(stateRoot, sessionId, epoch);
            await WaitForMetadataExitedAsync(Path.Combine(sessionDir, "holder-meta.json"), cts.Token).ConfigureAwait(false);
            await Assert.That(ProcessIdentityInspector.VerifyMatches(childIdentity)).IsFalse();
            await Assert.That(Directory.Exists(secretsDir)).IsFalse();

            await host.DisposeAsync().ConfigureAwait(false);
            using HolderFrameJournal journal = HolderFrameJournal.OpenOrRecover(Path.Combine(sessionDir, "journal.agjf"));
            await Assert.That(journal.ExitInfo).IsNotNull();
            await Assert.That(journal.ExitInfo!.Reason).IsEqualTo(ProcessExitReason.LeaseExpired);
        }
        finally
        {
            await host.DisposeAsync().ConfigureAwait(false);
            if (childIdentity.ProcessId > 0)
            {
                TryKillPid((int)childIdentity.ProcessId);
            }

            TryDeleteDirectory(childDir);
            TryDeleteDirectory(stateRoot);
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    [NotInParallel("HolderTests")]
    public async Task EnumerateOrphans_Lists_Detached_Child_And_ReapOrphan_Terminates_It()
    {
        string stateRoot = CreateTempDir();
        string childDir = CreateTempDir();
        SessionId sessionId = new("orphan-reap");
        const ulong epoch = 2UL;
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
        HolderProcessHost host = new(CreateDefaultOptions(stateRoot));
        await using (host.ConfigureAwait(false))
        {
            try
            {
                ISupervisedProcessHandle handle = (ISupervisedProcessHandle)await host
                    .LaunchAsync(new ProcessLaunchRequest(sessionId, epoch, BuildShellPlan(childDir, "echo alive; sleep 60")), cts.Token)
                    .ConfigureAwait(false);
                ProcessIdentity childIdentity = handle.Identity;
                _ = await ReadLineCountAsync(handle, 0, 1, cts.Token).ConfigureAwait(false);

                await handle.DetachAsync(cts.Token).ConfigureAwait(false);
                await handle.DisposeAsync().ConfigureAwait(false);

                IReadOnlyList<OrphanProcessInfo> orphans = await host.EnumerateOrphansAsync(cts.Token).ConfigureAwait(false);
                OrphanProcessInfo? found = FindOrphan(orphans, sessionId, epoch);
                await Assert.That(found).IsNotNull();
                await Assert.That(found!.IsAlive).IsTrue();
                await Assert.That(found.Identity.ProcessId).IsEqualTo(childIdentity.ProcessId);

                bool reaped = await host.ReapOrphanAsync(sessionId, epoch, cts.Token).ConfigureAwait(false);
                await Assert.That(reaped).IsTrue();
                await WaitForProcessExitAsync(childIdentity, cts.Token).ConfigureAwait(false);
                await Assert.That(ProcessIdentityInspector.VerifyMatches(childIdentity)).IsFalse();
            }
            finally
            {
                _ = await host.ReapOrphanAsync(sessionId, epoch, CancellationToken.None).ConfigureAwait(false);
                TryDeleteDirectory(childDir);
                TryDeleteDirectory(stateRoot);
            }
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    [NotInParallel("HolderTests")]
    public async Task Detached_Worker_Host_Holder_Survives_First_Host_And_Reattaches_From_Fresh_Host()
    {
        string? workerHostDll = ResolveWorkerHostDll();
        if (workerHostDll is null)
        {
            Skip.Test($"Built AgentSdk.Worker.Host.dll not found for net{Environment.Version.Major.ToString(CultureInfo.InvariantCulture)}.0.");
            return;
        }

        string stateRoot = CreateTempDir();
        string childDir = CreateTempDir();
        SessionId sessionId = new("detached-holder");
        const ulong epoch = 1UL;
        int holderPid = 0;
        ProcessIdentity childIdentity = default;
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(25));
        ProcessSupervisionOptions options = new()
        {
            StateRootDirectory = stateRoot,
            ParentLeaseTtl = TimeSpan.FromSeconds(30),
            LeaseRenewInterval = TimeSpan.FromSeconds(10),
            ReattachConnectTimeout = TimeSpan.FromSeconds(15),
            HolderExecutablePath = "dotnet",
            HolderBaseArguments = [workerHostDll],
        };

        try
        {
            (childIdentity, holderPid) = await LaunchAndDetachFromFirstHostAsync(options, sessionId, epoch, childDir, cts.Token)
                .ConfigureAwait(false);
            await VerifyReattachOnFreshHostAsync(options, sessionId, epoch, childIdentity, holderPid, cts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            if (childIdentity.ProcessId > 0)
            {
                TryKillPid((int)childIdentity.ProcessId);
            }

            if (holderPid > 0)
            {
                TryKillPid(holderPid);
            }

            TryDeleteDirectory(childDir);
            TryDeleteDirectory(stateRoot);
        }
    }

    private static async Task VerifyReattachedReplayAsync(
        HolderProcessHost host,
        SessionId sessionId,
        ulong epoch,
        ProcessIdentity expectedId,
        string childDir,
        CancellationToken ct)
    {
        ISupervisedProcessHandle? reattached = await host
            .TryReattachAsync(new ProcessReattachRequest(sessionId, epoch, AfterLine: 2, expectedId), ct)
            .ConfigureAwait(false);
        await Assert.That(reattached).IsNotNull();
        await using (reattached!.ConfigureAwait(false))
        {
            List<string> replayed = await ReadLineCountAsync(reattached, 2, 2, ct).ConfigureAwait(false);
            await Assert.That(string.Join(",", replayed)).IsEqualTo("line-3,line-4");

            await File.WriteAllBytesAsync(Path.Combine(childDir, "exit"), Array.Empty<byte>(), ct).ConfigureAwait(false);
            ProcessExitInfo exitInfo = await reattached.WaitForExitAsync(ct).ConfigureAwait(false);
            await Assert.That(exitInfo.Reason).IsEqualTo(ProcessExitReason.Normal);
            await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
        }
    }

    private static async Task<(ProcessIdentity ChildIdentity, int HolderPid)> LaunchAndDetachFromFirstHostAsync(
        ProcessSupervisionOptions options,
        SessionId sessionId,
        ulong epoch,
        string childDir,
        CancellationToken ct)
    {
        HolderProcessHost host1 = new(options);
        await using (host1.ConfigureAwait(false))
        {
            string script = "echo tick-1; IFS= read -r cmd || exit 1; echo tick-2; exit 0";
            ISupervisedProcessHandle handle1 = (ISupervisedProcessHandle)await host1
                .LaunchAsync(new ProcessLaunchRequest(sessionId, epoch, BuildShellPlan(childDir, script)), ct)
                .ConfigureAwait(false);

            List<string> initialLines = await ReadLineCountAsync(handle1, 0, 1, ct).ConfigureAwait(false);
            await Assert.That(initialLines[0]).IsEqualTo("tick-1");

            ProcessIdentity childIdentity = handle1.Identity;
            string metaPath = Path.Combine(GetSessionStateDir(options.StateRootDirectory!, sessionId, epoch), "holder-meta.json");
            int holderPid = await ReadHolderProcessIdAsync(metaPath, ct).ConfigureAwait(false);

            await handle1.DetachAsync(ct).ConfigureAwait(false);
            await handle1.DisposeAsync().ConfigureAwait(false);
            return (childIdentity, holderPid);
        }
    }

    private static async Task VerifyReattachOnFreshHostAsync(
        ProcessSupervisionOptions options,
        SessionId sessionId,
        ulong epoch,
        ProcessIdentity childIdentity,
        int holderPid,
        CancellationToken ct)
    {
        await Assert.That(ProcessIdentityInspector.TryInspect(holderPid)).IsNotNull();

        HolderProcessHost host2 = new(options);
        await using (host2.ConfigureAwait(false))
        {
            ISupervisedProcessHandle? reattached = await host2
                .TryReattachAsync(new ProcessReattachRequest(sessionId, epoch, AfterLine: 1, childIdentity), ct)
                .ConfigureAwait(false);
            await Assert.That(reattached).IsNotNull();
            await using (reattached!.ConfigureAwait(false))
            {
                await reattached.WriteLineAsync("go"u8.ToArray(), ct).ConfigureAwait(false);
                List<string> afterLines = await ReadAllLinesAsync(reattached, afterLine: 1, ct).ConfigureAwait(false);
                await Assert.That(string.Join(",", afterLines)).IsEqualTo("tick-2");

                ProcessExitInfo exitInfo = await reattached.WaitForExitAsync(ct).ConfigureAwait(false);
                await Assert.That(exitInfo.Reason).IsEqualTo(ProcessExitReason.Normal);
                await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
            }
        }
    }

    private static ProcessSupervisionOptions CreateDefaultOptions(string stateRoot)
    {
        return new ProcessSupervisionOptions
        {
            StateRootDirectory = stateRoot,
            ParentLeaseTtl = TimeSpan.FromSeconds(30),
            LeaseRenewInterval = TimeSpan.FromSeconds(10),
        };
    }

    private static AgentLaunchPlan BuildShellPlan(string workingDir, string script)
    {
        return new AgentLaunchPlan
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-c", script],
            WorkingDirectory = workingDir,
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin",
                ["TMPDIR"] = workingDir,
            },
        };
    }

    private static async Task<List<string>> ReadLineCountAsync(
        ISupervisedProcessHandle handle,
        ulong afterLine,
        int expectedCount,
        CancellationToken ct)
    {
        List<string> lines = [];
        await foreach (TimestampedLine line in handle.ReadLinesAsync(afterLine, ct).ConfigureAwait(false))
        {
            lines.Add(Encoding.UTF8.GetString(line.Payload.Span));
            if (lines.Count >= expectedCount)
            {
                break;
            }
        }

        return lines;
    }

    private static async Task<List<string>> ReadAllLinesAsync(
        ISupervisedProcessHandle handle,
        ulong afterLine,
        CancellationToken ct)
    {
        List<string> lines = [];
        await foreach (TimestampedLine line in handle.ReadLinesAsync(afterLine, ct).ConfigureAwait(false))
        {
            lines.Add(Encoding.UTF8.GetString(line.Payload.Span));
        }

        return lines;
    }

    private static async Task WaitForMetadataExitedAsync(string metaPath, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(metaPath))
            {
                using JsonDocument? doc = await TryReadJsonDocumentAsync(metaPath, ct).ConfigureAwait(false);
                if (doc is not null
                    && doc.RootElement.TryGetProperty("exited", out JsonElement exitedProp)
                    && exitedProp.GetBoolean())
                {
                    return;
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> ReadHolderProcessIdAsync(string metaPath, CancellationToken ct)
    {
        using JsonDocument doc = await TryReadJsonDocumentAsync(metaPath, ct).ConfigureAwait(false)
            ?? throw new IOException($"Could not read holder metadata '{metaPath}'.");
        return doc.RootElement.GetProperty("holderProcessId").GetInt32();
    }

    private static async Task<JsonDocument?> TryReadJsonDocumentAsync(string path, CancellationToken ct)
    {
        try
        {
            FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
            await using (stream.ConfigureAwait(false))
            {
                return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static async Task WaitForProcessExitAsync(ProcessIdentity identity, CancellationToken ct)
    {
        while (ProcessIdentityInspector.VerifyMatches(identity))
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct).ConfigureAwait(false);
        }
    }

    private static OrphanProcessInfo? FindOrphan(
        IReadOnlyList<OrphanProcessInfo> orphans,
        SessionId sessionId,
        ulong epoch)
    {
        for (int i = 0; i < orphans.Count; i++)
        {
            OrphanProcessInfo item = orphans[i];
            if (string.Equals(item.SessionId.Value, sessionId.Value, StringComparison.Ordinal)
                && item.AgentEpoch == epoch)
            {
                return item;
            }
        }

        return null;
    }

    private static string? ResolveWorkerHostDll()
    {
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? artifactsBin = Directory.GetParent(baseDir)?.Parent?.FullName;
        if (string.IsNullOrEmpty(artifactsBin))
        {
            return null;
        }

        string tfm = $"net{Environment.Version.Major.ToString(CultureInfo.InvariantCulture)}.0";
        string[] candidates =
        [
            Path.Combine(artifactsBin, "AgentSdk.Worker.Host", $"release_{tfm}", "AgentSdk.Worker.Host.dll"),
            Path.Combine(artifactsBin, "AgentSdk.Worker.Host", $"debug_{tfm}", "AgentSdk.Worker.Host.dll"),
        ];

        for (int i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
            {
                return candidates[i];
            }
        }

        return null;
    }

    private static string GetSessionStateDir(string stateRoot, SessionId sessionId, ulong epoch)
    {
        return Path.Combine(stateRoot, sessionId.Value, epoch.ToString(CultureInfo.InvariantCulture));
    }

    private static string CreateTempDir()
    {
        string shortId = Guid.NewGuid().ToString("N")[..12];
        string path = Path.Combine(Path.GetTempPath(), $"hcr-{shortId}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryKillPid(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already exited.
        }
    }

    private static void TryDeleteDirectory(string path)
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
            // Best-effort cleanup.
        }
    }
}
