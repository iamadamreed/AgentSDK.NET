using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Git;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Runtime;
using AgentSdk.Session.Storage;
using AgentSdk.Testing;
using NATS.Client.Core;
using NATS.Client.ObjectStore;
using NATS.Client.ObjectStore.Models;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class M11WorkspaceAndSessionMigrationTests
{
    private const int UnixSymlinkMode = 0xA1FF;

    [Test]
    public async Task NatsArtifactStore_Streams_MultiMegabyte_Blob_Verifies_Sha256_And_Enforces_SingleHop_Links()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsArtifactStore store = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            byte[] payload = CreateDeterministicPayload((512 * 1024 * 5) + 137);
            string expectedSha = Convert.ToHexStringLower(SHA256.HashData(payload));

            await VerifyMultiMegabyteStreamingAndPrecheckAsync(store, payload, expectedSha).ConfigureAwait(false);
            await VerifySingleHopLinksAndChainRejectionAsync(store, payload, expectedSha).ConfigureAwait(false);
            await VerifyArtifactStreamInterfaceRoundTripAsync(store, payload, expectedSha).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task SafeGitWorkspaceCloner_Keeps_FileProtocol_Disabled_For_Bundle_Operations()
    {
        FakeProcessHost fakeHost = new();
        fakeHost.EnqueueScript(new FakeProcessSessionScript { ExitCode = 0, ExitReason = ProcessExitReason.Normal });
        fakeHost.EnqueueScript(new FakeProcessSessionScript { ExitCode = 0, ExitReason = ProcessExitReason.Normal });
        fakeHost.EnqueueScript(new FakeProcessSessionScript { ExitCode = 0, ExitReason = ProcessExitReason.Normal });

        string repoDir = Path.Combine(Path.GetTempPath(), $"agentsdk-git-fake-{Guid.NewGuid():N}");
        string bundlePath = Path.Combine(repoDir, "inc.bundle");
        SafeGitWorkspaceCloner cloner = new(fakeHost, "git");

        await cloner.CreateIncrementalBundleAsync(repoDir, bundlePath, baseCommitSha: "0123456789abcdef", targetRef: "HEAD")
            .ConfigureAwait(false);
        await cloner.ApplyVerifiedBundleAsync(repoDir, bundlePath).ConfigureAwait(false);

        await Assert.That(fakeHost.LaunchRequests.Count).IsEqualTo(3);
        foreach (ProcessLaunchRequest request in fakeHost.LaunchRequests)
        {
            await Assert.That(request.Plan.Arguments).Contains("protocol.file.allow=never");
            await Assert.That(request.Plan.Arguments).DoesNotContain("protocol.file.allow=always");
            await Assert.That(request.Plan.Environment["GIT_ALLOW_PROTOCOL"]).IsEqualTo("https:ssh");
        }

        await Assert.That(fakeHost.LaunchRequests[0].Plan.Arguments).Contains("bundle");
        await Assert.That(fakeHost.LaunchRequests[0].Plan.Arguments).Contains("create");
        await Assert.That(fakeHost.LaunchRequests[1].Plan.Arguments).Contains("verify");
        await Assert.That(fakeHost.LaunchRequests[2].Plan.Arguments).Contains("unbundle");
    }

    [Test]
    public async Task NatsWorkspaceSynchronizer_Exports_And_Imports_Bundle_Patch_And_Untracked_Files()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            string tempRoot = CreateTempDirectory();
            try
            {
                await RunRealGitWorkspaceSyncRoundTripAsync(conn, provisioner, subjects, tempRoot).ConfigureAwait(false);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }
    }

    [Test]
    public async Task NatsWorkspaceSynchronizer_Rejects_ZipSlip_GitDir_Symlinks_And_ApfsCaseCollisions()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string targetDir = Path.Combine(tempRoot, "target");
            Directory.CreateDirectory(targetDir);

            string zipSlipPath = CreateZipWithEntries(tempRoot, "slip.zip", [("../escape.txt", "bad", 0)]);
            await Assert.That(async () =>
                await NatsWorkspaceSynchronizer.ExtractVerifiedUntrackedArchiveAsync(zipSlipPath, targetDir).ConfigureAwait(false))
                .Throws<InvalidDataException>();

            string gitDirPath = CreateZipWithEntries(tempRoot, "git.zip", [(".git/config", "evil", 0)]);
            await Assert.That(async () =>
                await NatsWorkspaceSynchronizer.ExtractVerifiedUntrackedArchiveAsync(gitDirPath, targetDir).ConfigureAwait(false))
                .Throws<InvalidDataException>();

            string symlinkPath = CreateZipWithEntries(tempRoot, "sym.zip", [("link.txt", "/etc/passwd", UnixSymlinkMode << 16)]);
            await Assert.That(async () =>
                await NatsWorkspaceSynchronizer.ExtractVerifiedUntrackedArchiveAsync(symlinkPath, targetDir).ConfigureAwait(false))
                .Throws<InvalidDataException>();

            string collisionPath = CreateZipWithEntries(tempRoot, "case.zip", [("README.md", "a", 0), ("readme.md", "b", 0)]);
            await Assert.That(async () =>
                await NatsWorkspaceSynchronizer.ExtractVerifiedUntrackedArchiveAsync(collisionPath, targetDir).ConfigureAwait(false))
                .Throws<InvalidOperationException>();
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [Test]
    public async Task NatsSessionCheckpointStore_Strips_Credentials_Remaps_Cwd_And_Validates_Agy_Sqlite()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsArtifactStore artifactStore = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            NatsSessionCheckpointStore checkpointStore = new(artifactStore);

            string tempRoot = CreateTempDirectory();
            try
            {
                await VerifyGrokCheckpointStripAndRemapAsync(checkpointStore, tempRoot).ConfigureAwait(false);
                await VerifyAntigravitySqliteValidationAsync(checkpointStore, tempRoot).ConfigureAwait(false);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }
    }

    [Test]
    public async Task SessionRuntime_SleepAsync_Exports_Checkpoint_And_CrossHost_Wake_Restores_With_Remapped_Cwd()
    {
        NatsBrokerFixture broker = await NatsBrokerFixture.GetSharedAsync().ConfigureAwait(false);
        NatsConnection conn = await NatsBrokerFixture.CreateConnectionAsync(broker.Url).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false))
        {
            (_, SubjectRegistry subjects, NatsFabricProvisioner provisioner) = NatsBrokerFixture.CreateIsolatedFabric(conn);
            await provisioner.ProvisionAsync().ConfigureAwait(false);

            NatsArtifactStore artifactStore = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
            NatsSessionCheckpointStore checkpointStore = new(artifactStore);

            string tempRoot = CreateTempDirectory();
            try
            {
                await RunCrossHostSleepAndRestoreAsync(checkpointStore, artifactStore, tempRoot).ConfigureAwait(false);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }
    }

    private static async Task VerifyMultiMegabyteStreamingAndPrecheckAsync(
        NatsArtifactStore store,
        byte[] payload,
        string expectedSha)
    {
        const string objectKey = "blob.multi-mb";
        using MemoryStream input = new(payload, writable: false);
        (string storedKey, string storedSha, long storedSize) = await store
            .PutObjectStreamAsync(objectKey, input, "application/octet-stream", "large streaming blob")
            .ConfigureAwait(false);

        await Assert.That(storedKey).IsEqualTo(objectKey);
        await Assert.That(storedSha).IsEqualTo(expectedSha);
        await Assert.That(storedSize).IsEqualTo(payload.LongLength);

        ObjectMetadata? info = await store.GetObjectInfoAsync(objectKey).ConfigureAwait(false);
        await Assert.That(info).IsNotNull();
        await Assert.That(info!.Size).IsEqualTo((ulong)payload.LongLength);
        await Assert.That(info.Options?.MaxChunkSize).IsEqualTo(NatsArtifactStore.DefaultMaxChunkSizeBytes);

        using MemoryStream tiny = new();
        await Assert.That(async () =>
            await store.DownloadObjectStreamAsync(objectKey, tiny, expectedSha, maxSizeBytes: 1024).ConfigureAwait(false))
            .Throws<InvalidDataException>();

        using MemoryStream output = new();
        await store.DownloadObjectStreamAsync(objectKey, output, expectedSha, maxSizeBytes: payload.LongLength)
            .ConfigureAwait(false);
        await Assert.That(output.ToArray().AsSpan().SequenceEqual(payload)).IsTrue();

        using MemoryStream wrongShaOut = new();
        string wrongSha = new('0', 64);
        await Assert.That(async () =>
            await store.DownloadObjectStreamAsync(objectKey, wrongShaOut, wrongSha).ConfigureAwait(false))
            .Throws<AgentProtocolException>();
    }

    private static async Task VerifySingleHopLinksAndChainRejectionAsync(
        NatsArtifactStore store,
        byte[] payload,
        string expectedSha)
    {
        const string targetKey = "blob.multi-mb";
        const string linkKey = "blob.latest";
        const string chainedLinkKey = "blob.chained";

        ObjectMetadata linkMeta = await store.AddLinkAsync(linkKey, targetKey).ConfigureAwait(false);
        await Assert.That(linkMeta.Options?.Link?.Name).IsEqualTo(targetKey);

        using MemoryStream linkedOut = new();
        await store.DownloadObjectStreamAsync(linkKey, linkedOut, expectedSha, maxSizeBytes: payload.LongLength)
            .ConfigureAwait(false);
        await Assert.That(linkedOut.ToArray().AsSpan().SequenceEqual(payload)).IsTrue();

        using MemoryStream oversizedLinkOut = new();
        await Assert.That(async () =>
            await store.DownloadObjectStreamAsync(linkKey, oversizedLinkOut, expectedSha, maxSizeBytes: 1024).ConfigureAwait(false))
            .Throws<InvalidDataException>();

        await Assert.That(async () =>
            await store.AddLinkAsync(chainedLinkKey, linkKey).ConfigureAwait(false))
            .Throws<InvalidOperationException>();
    }

    private static async Task VerifyArtifactStreamInterfaceRoundTripAsync(
        NatsArtifactStore store,
        byte[] payload,
        string expectedSha)
    {
        IArtifactStore iface = store;
        using MemoryStream input = new(payload, writable: false);
        ArtifactMetadata meta = await iface
            .PutStreamAsync("run-stream", "large.bin", "application/octet-stream", input, createdBy: "worker-a")
            .ConfigureAwait(false);
        await Assert.That(meta.Sha256).IsEqualTo(expectedSha);
        await Assert.That(meta.Bytes).IsEqualTo(payload.LongLength);

        Stream? readStream = await iface.OpenReadAsync("run-stream", "large.bin").ConfigureAwait(false);
        await Assert.That(readStream).IsNotNull();
        await using (readStream!.ConfigureAwait(false))
        {
            using MemoryStream copy = new();
            await readStream.CopyToAsync(copy).ConfigureAwait(false);
            await Assert.That(copy.ToArray().AsSpan().SequenceEqual(payload)).IsTrue();
        }
    }

    private static async Task RunRealGitWorkspaceSyncRoundTripAsync(
        NatsConnection conn,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        string tempRoot)
    {
        LocalProcessHost processHost = new();
        SafeGitWorkspaceCloner cloner = new(processHost, "git");
        NatsArtifactStore artifactStore = new(conn, provisioner, subjects, NatsSerializerFactory.CreateDefault());
        NatsWorkspaceSynchronizer sync = new(artifactStore, cloner);

        string sourceRepo = Path.Combine(tempRoot, "source-repo");
        string targetRepo = Path.Combine(tempRoot, "target-repo");
        Directory.CreateDirectory(sourceRepo);
        Directory.CreateDirectory(targetRepo);

        await RunGitOrThrowAsync(cloner, sourceRepo, ["init"]).ConfigureAwait(false);
        await RunGitOrThrowAsync(cloner, sourceRepo, ["config", "user.email", "test@example.invalid"]).ConfigureAwait(false);
        await RunGitOrThrowAsync(cloner, sourceRepo, ["config", "user.name", "Test User"]).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(sourceRepo, "tracked.txt"), "base-line\n").ConfigureAwait(false);
        await RunGitOrThrowAsync(cloner, sourceRepo, ["add", "tracked.txt"]).ConfigureAwait(false);
        await RunGitOrThrowAsync(cloner, sourceRepo, ["commit", "-m", "base"]).ConfigureAwait(false);
        string baseSha = await GetHeadShaAsync(cloner, sourceRepo).ConfigureAwait(false);

        await cloner.CloneIsolatedWorkspaceAsync(sourceRepo, targetRepo).ConfigureAwait(false);

        await File.WriteAllTextAsync(Path.Combine(sourceRepo, "committed.txt"), "committed-v2\n").ConfigureAwait(false);
        await RunGitOrThrowAsync(cloner, sourceRepo, ["add", "committed.txt"]).ConfigureAwait(false);
        await RunGitOrThrowAsync(cloner, sourceRepo, ["commit", "-m", "second"]).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(sourceRepo, "tracked.txt"), "dirty-tracked-change\n").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(sourceRepo, "untracked.txt"), "untracked-note\n").ConfigureAwait(false);

        WorkspaceBundleManifest manifest = await sync.ExportAsync(new RunId("run-sync-1"), sourceRepo, baseSha).ConfigureAwait(false);
        await Assert.That(manifest.BundleObjectKey).IsNotNull();
        await Assert.That(manifest.TrackedPatchObjectKey).IsNotNull();
        await Assert.That(manifest.UntrackedArchiveObjectKey).IsNotNull();
        await Assert.That(manifest.TotalBytes).IsGreaterThan(0L);

        await sync.ImportAsync(manifest, targetRepo).ConfigureAwait(false);

        await Assert.That(await File.ReadAllTextAsync(Path.Combine(targetRepo, "committed.txt")).ConfigureAwait(false))
            .IsEqualTo("committed-v2\n");
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(targetRepo, "tracked.txt")).ConfigureAwait(false))
            .IsEqualTo("dirty-tracked-change\n");
        await Assert.That(await File.ReadAllTextAsync(Path.Combine(targetRepo, "untracked.txt")).ConfigureAwait(false))
            .IsEqualTo("untracked-note\n");
    }

    private static async Task VerifyGrokCheckpointStripAndRemapAsync(
        NatsSessionCheckpointStore checkpointStore,
        string tempRoot)
    {
        string sourceConfig = Path.Combine(tempRoot, "grok-src-cfg");
        string targetConfig = Path.Combine(tempRoot, "grok-dst-cfg");
        string sourceWorkDir = Path.Combine(tempRoot, "host-a-work");
        string targetWorkDir = Path.Combine(tempRoot, "host-b-work");
        string srcEncoded = NatsSessionCheckpointStore.EncodeWorkingDirectory(sourceWorkDir);
        string dstEncoded = NatsSessionCheckpointStore.EncodeWorkingDirectory(targetWorkDir);

        string srcSessionDir = Path.Combine(sourceConfig, "grok-home", "sessions", srcEncoded);
        Directory.CreateDirectory(srcSessionDir);
        await File.WriteAllTextAsync(Path.Combine(srcSessionDir, "v-grok.json"), "{\"ok\":true}").ConfigureAwait(false);
        await WriteExcludedTestFilesAsync(sourceConfig).ConfigureAwait(false);

        SessionId sid = new("sess-grok-ckpt");
        SessionCheckpointManifest manifest = await checkpointStore
            .ExportFromConfigDirectoryAsync(sid, AgentProviderId.Grok, agentEpoch: 3, sourceConfig, "v-grok", sourceWorkDir)
            .ConfigureAwait(false);

        await Assert.That(manifest.ObjectKey).StartsWith($"ckpt.{sid.Value}.3.");
        await checkpointStore.RestoreToConfigDirectoryAsync(manifest, targetConfig, targetWorkDir).ConfigureAwait(false);

        string remappedFile = Path.Combine(targetConfig, "grok-home", "sessions", dstEncoded, "v-grok.json");
        await Assert.That(File.Exists(remappedFile)).IsTrue();
        await AssertNoExcludedFilesExistAsync(targetConfig).ConfigureAwait(false);
    }

    private static async Task VerifyAntigravitySqliteValidationAsync(
        NatsSessionCheckpointStore checkpointStore,
        string tempRoot)
    {
        string goodConfig = Path.Combine(tempRoot, "agy-good-cfg");
        string badConfig = Path.Combine(tempRoot, "agy-bad-cfg");
        string restoreConfig = Path.Combine(tempRoot, "agy-restore-cfg");
        string goodConvDir = Path.Combine(goodConfig, "home", ".gemini", "antigravity-cli", "conversations");
        string badConvDir = Path.Combine(badConfig, "home", ".gemini", "antigravity-cli", "conversations");
        Directory.CreateDirectory(goodConvDir);
        Directory.CreateDirectory(badConvDir);

        byte[] validSqlite = [.. Encoding.ASCII.GetBytes("SQLite format 3\0"), .. new byte[128]];
        await File.WriteAllBytesAsync(Path.Combine(goodConvDir, "v-agy.db"), validSqlite).ConfigureAwait(false);
        await File.WriteAllBytesAsync(Path.Combine(badConvDir, "v-agy.db"), Encoding.ASCII.GetBytes("not-a-sqlite-file")).ConfigureAwait(false);

        SessionId sid = new("sess-agy-ckpt");
        SessionCheckpointManifest manifest = await checkpointStore
            .ExportFromConfigDirectoryAsync(sid, AgentProviderId.Antigravity, agentEpoch: 1, goodConfig, "v-agy")
            .ConfigureAwait(false);
        await checkpointStore.RestoreToConfigDirectoryAsync(manifest, restoreConfig).ConfigureAwait(false);

        string restoredDb = Path.Combine(restoreConfig, "home", ".gemini", "antigravity-cli", "conversations", "v-agy.db");
        await Assert.That(File.Exists(restoredDb)).IsTrue();
        await Assert.That((await File.ReadAllBytesAsync(restoredDb).ConfigureAwait(false)).AsSpan().SequenceEqual(validSqlite)).IsTrue();

        await Assert.That(async () =>
            await checkpointStore.ExportFromConfigDirectoryAsync(sid, AgentProviderId.Antigravity, 2, badConfig, "v-agy").ConfigureAwait(false))
            .Throws<InvalidDataException>();
    }

    private static async Task RunCrossHostSleepAndRestoreAsync(
        NatsSessionCheckpointStore checkpointStore,
        NatsArtifactStore artifactStore,
        string tempRoot)
    {
        SessionId sid = new($"sess-mig-{Guid.NewGuid():N}"[..16]);
        const string vendorSid = "claude-vendor-1";
        string hostAWork = Path.Combine(tempRoot, "host-a", "project");
        string hostBWork = Path.Combine(tempRoot, "host-b", "project");
        string hostAConfig = Path.Combine(tempRoot, "host-a-cfg");
        string hostBConfig = Path.Combine(tempRoot, "host-b-cfg");

        string srcEncoded = NatsSessionCheckpointStore.EncodeWorkingDirectory(hostAWork);
        string dstEncoded = NatsSessionCheckpointStore.EncodeWorkingDirectory(hostBWork);
        string transcriptDir = Path.Combine(hostAConfig, "claude", "projects", srcEncoded);
        Directory.CreateDirectory(transcriptDir);
        await File.WriteAllTextAsync(Path.Combine(transcriptDir, $"{vendorSid}.jsonl"), "{\"turn\":1}\n").ConfigureAwait(false);
        await WriteExcludedTestFilesAsync(hostAConfig).ConfigureAwait(false);

        InMemorySessionStore sessionStore = new();
        SessionSnapshot snapshot = SessionTestFixtures.CreateSnapshot(sid, AgentProviderId.Claude, SessionState.WarmIdle, lastSequence: 0) with
        {
            VendorSessionId = vendorSid,
            AgentEpoch = 2,
        };

        SessionRuntime hostARuntime = CreateClaudeRuntime(snapshot, sessionStore, hostAWork, hostAConfig, Path.Combine(tempRoot, "host-a-tmp"), checkpointStore, StartMode.New);
        await using (hostARuntime.ConfigureAwait(false))
        {
            await hostARuntime.SleepAsync().ConfigureAwait(false);
        }

        await AssertCheckpointAndLinkStoredAsync(checkpointStore, artifactStore, sid).ConfigureAwait(false);

        SessionSnapshot hostBSnapshot = (await sessionStore.GetAsync(sid).ConfigureAwait(false))! with { State = SessionState.AsleepIdle };
        SessionRuntime hostBRuntime = CreateClaudeRuntime(hostBSnapshot, sessionStore, hostBWork, hostBConfig, Path.Combine(tempRoot, "host-b-tmp"), checkpointStore, StartMode.Resume);
        await using (hostBRuntime.ConfigureAwait(false))
        {
            bool restored = await hostBRuntime.TryRestoreLatestCheckpointAsync().ConfigureAwait(false);
            await Assert.That(restored).IsTrue();
        }

        string remappedTranscript = Path.Combine(hostBConfig, "claude", "projects", dstEncoded, $"{vendorSid}.jsonl");
        string oldTranscript = Path.Combine(hostBConfig, "claude", "projects", srcEncoded, $"{vendorSid}.jsonl");
        await Assert.That(File.Exists(remappedTranscript)).IsTrue();
        await Assert.That(File.Exists(oldTranscript)).IsFalse();
        await Assert.That(await File.ReadAllTextAsync(remappedTranscript).ConfigureAwait(false)).IsEqualTo("{\"turn\":1}\n");
        await AssertNoExcludedFilesExistAsync(hostBConfig).ConfigureAwait(false);
    }

    private static async Task AssertCheckpointAndLinkStoredAsync(
        NatsSessionCheckpointStore checkpointStore,
        NatsArtifactStore artifactStore,
        SessionId sid)
    {
        SessionCheckpointManifest? latest = await checkpointStore.TryGetLatestManifestAsync(sid).ConfigureAwait(false);
        await Assert.That(latest).IsNotNull();
        await Assert.That(latest!.ObjectKey).StartsWith($"ckpt.{sid.Value}.");
        ObjectMetadata? linkInfo = await artifactStore.GetObjectInfoAsync(NatsSessionCheckpointStore.BuildLatestLinkKey(sid))
            .ConfigureAwait(false);
        await Assert.That(linkInfo?.Options?.Link?.Name).IsEqualTo(latest.ObjectKey);
    }

    private static SessionRuntime CreateClaudeRuntime(
        SessionSnapshot snapshot,
        InMemorySessionStore sessionStore,
        string workDir,
        string configDir,
        string tempDir,
        NatsSessionCheckpointStore checkpointStore,
        StartMode startMode) => new(new SessionRuntimeOptions
        {
            InitialSnapshot = snapshot,
            Driver = new InMemoryHarnessDriver(AgentProviderId.Claude),
            ProcessHost = new FakeProcessHost(),
            Journal = sessionStore,
            Registry = sessionStore,
            PermissionPolicy = AllowAllPermissionPolicy.Instance,
            WorkingDirectory = workDir,
            ConfigDirectory = configDir,
            TempDirectory = tempDir,
            SystemPromptSnapshot = "sys",
            InitialStartMode = startMode,
            CheckpointStore = checkpointStore,
        });

    private static async Task WriteExcludedTestFilesAsync(string configDir)
    {
        Directory.CreateDirectory(Path.Combine(configDir, "logs"));
        Directory.CreateDirectory(Path.Combine(configDir, "skill-bin"));
        await File.WriteAllTextAsync(Path.Combine(configDir, ".credentials.json"), "secret").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(configDir, "session.oauth.json"), "secret").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(configDir, "auth.json"), "secret").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(configDir, "runtime.lock"), "lock").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(configDir, "debug.log"), "log").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(configDir, "logs", "agent.txt"), "log").ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(configDir, "skill-bin", "tool"), "bin").ConfigureAwait(false);
    }

    private static async Task AssertNoExcludedFilesExistAsync(string configDir)
    {
        await Assert.That(File.Exists(Path.Combine(configDir, ".credentials.json"))).IsFalse();
        await Assert.That(File.Exists(Path.Combine(configDir, "session.oauth.json"))).IsFalse();
        await Assert.That(File.Exists(Path.Combine(configDir, "auth.json"))).IsFalse();
        await Assert.That(File.Exists(Path.Combine(configDir, "runtime.lock"))).IsFalse();
        await Assert.That(File.Exists(Path.Combine(configDir, "debug.log"))).IsFalse();
        await Assert.That(Directory.Exists(Path.Combine(configDir, "logs"))).IsFalse();
        await Assert.That(Directory.Exists(Path.Combine(configDir, "skill-bin"))).IsFalse();
    }

    private static async Task RunGitOrThrowAsync(SafeGitWorkspaceCloner cloner, string workDir, IReadOnlyList<string> args)
    {
        ProcessExitInfo exit = await cloner.RunSafeGitCommandAsync(workDir, args).ConfigureAwait(false);
        if (exit.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed ({exit.ExitCode}): {exit.StderrTail}");
        }
    }

    private static async Task<string> GetHeadShaAsync(SafeGitWorkspaceCloner cloner, string workDir)
    {
        (ProcessExitInfo exit, IReadOnlyList<string> lines) = await cloner
            .RunSafeGitCommandCaptureLinesAsync(workDir, ["rev-parse", "HEAD"])
            .ConfigureAwait(false);
        if (exit.ExitCode != 0 || lines.Count == 0)
        {
            throw new InvalidOperationException($"git rev-parse HEAD failed ({exit.ExitCode}): {exit.StderrTail}");
        }

        return lines[0].Trim();
    }

    private static byte[] CreateDeterministicPayload(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 31 + 17) & 0xFF);
        }

        return data;
    }

    private static string CreateZipWithEntries(
        string directory,
        string fileName,
        IReadOnlyList<(string Name, string Content, int ExternalAttributes)> entries)
    {
        string path = Path.Combine(directory, fileName);
        using FileStream fs = File.Create(path);
        using ZipArchive archive = new(fs, ZipArchiveMode.Create, leaveOpen: false);
        foreach ((string name, string content, int externalAttributes) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            entry.ExternalAttributes = externalAttributes;
            using StreamWriter writer = new(entry.Open(), Encoding.UTF8, leaveOpen: false);
            writer.Write(content);
        }

        return path;
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-m11-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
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
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class AllowAllPermissionPolicy : IPermissionPolicy
    {
        public static readonly AllowAllPermissionPolicy Instance = new();

        public ValueTask<ToolPermissionDecision> EvaluateAsync(ToolPermissionRequest request, CancellationToken ct = default) =>
            ValueTask.FromResult(new ToolPermissionDecision(Allowed: true));
    }
}
