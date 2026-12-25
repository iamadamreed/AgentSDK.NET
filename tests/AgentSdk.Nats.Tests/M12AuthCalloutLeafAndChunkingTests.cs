using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Git;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Security;
using AgentSdk.Nats.Serialization;
using AgentSdk.StageGates.Triage;
using Microsoft.Extensions.Time.Testing;
using NATS.Client.Core;
using NATS.Client.JetStream.Models;
using NATS.Client.KeyValueStore;
using NATS.Jwt;
using NATS.Jwt.Models;
using NATS.NKeys;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class M12AuthCalloutLeafAndChunkingTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task ScopedUserIssuer_Issues_Worker_Jwt_With_LeastPrivilege_And_5To15m_Lifetime()
    {
        using KeyPair account = KeyPair.CreatePair(PrefixByte.Account);
        using KeyPair workerKey = KeyPair.CreatePair(PrefixByte.User);
        SubjectRegistry subjects = new("ag");
        FakeTimeProvider clock = new(BaseTime);
        NatsScopedUserIssuer issuer = new(account, subjects, timeProvider: clock);

        NatsScopedUserIssuer.IssuedUserJwt issued = issuer.IssueUserJwt(new NatsScopedUserIssuer.ScopedUserRequest(
            UserPublicKey: workerKey.GetPublicKey(),
            Name: "worker-alpha",
            Role: NatsScopedUserIssuer.ScopedRole.Worker,
            WorkerId: new WorkerId("w-alpha"),
            PoolProfile: "prod",
            PoolOs: "linux",
            PoolHarness: "codex",
            Lifetime: TimeSpan.FromMinutes(10)));

        await Assert.That(issued.ExpiresAt - issued.IssuedAt).IsEqualTo(TimeSpan.FromMinutes(10));
        await Assert.That(issued.PublishAllow.Contains("ag.ev.*", StringComparer.Ordinal)).IsTrue();
        await Assert.That(issued.PublishAllow.Contains("ag.worker.w-alpha.>", StringComparer.Ordinal)).IsTrue();
        await Assert.That(issued.PublishDeny.Contains("$KV.AG_CAPABILITIES.>", StringComparer.Ordinal)).IsTrue();
        await Assert.That(issued.PublishDeny.Contains("ag.inbox.>", StringComparer.Ordinal)).IsTrue();
        await Assert.That(issued.SubscribeAllow.Contains("ag.fx.host.w-alpha.*", StringComparer.Ordinal)).IsTrue();
        await Assert.That(issued.SubscribeAllow.Contains("ag.fx.pool.prod.linux.codex.*", StringComparer.Ordinal)).IsTrue();
        await Assert.That(issued.SubscribeAllow.Contains("$KV.AG_CAPABILITIES.>", StringComparer.Ordinal)).IsTrue();

        AuthCalloutUserClaims? decoded = NatsScopedUserIssuer.DecodeAndVerifyUserClaims(
            issued.Jwt,
            account.GetPublicKey());
        await Assert.That(decoded).IsNotNull();
        await Assert.That(decoded!.Subject).IsEqualTo(workerKey.GetPublicKey());
        await Assert.That(decoded.User!.Pub!.Deny!.Contains("ag.inbox.>", StringComparer.Ordinal)).IsTrue();
        await Assert.That(decoded.Expires).IsEqualTo(BaseTime.AddMinutes(10).ToUnixTimeSeconds());
    }

    [Test]
    public async Task ScopedUserIssuer_Rejects_OutOfRange_Lifetimes_And_Tampered_Signatures()
    {
        using KeyPair account = KeyPair.CreatePair(PrefixByte.Account);
        using KeyPair otherAccount = KeyPair.CreatePair(PrefixByte.Account);
        using KeyPair userKey = KeyPair.CreatePair(PrefixByte.User);
        NatsScopedUserIssuer issuer = new(account, new SubjectRegistry("ag"));

        await Assert.That(() => issuer.IssueUserJwt(new NatsScopedUserIssuer.ScopedUserRequest(
                userKey.GetPublicKey(), "too-short", NatsScopedUserIssuer.ScopedRole.Client, ClientId: "c1", Lifetime: TimeSpan.FromMinutes(4))))
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(() => issuer.IssueUserJwt(new NatsScopedUserIssuer.ScopedUserRequest(
                userKey.GetPublicKey(), "too-long", NatsScopedUserIssuer.ScopedRole.Client, ClientId: "c1", Lifetime: TimeSpan.FromMinutes(16))))
            .Throws<ArgumentOutOfRangeException>();

        NatsScopedUserIssuer.IssuedUserJwt issued = issuer.IssueUserJwt(new NatsScopedUserIssuer.ScopedUserRequest(
            userKey.GetPublicKey(), "valid-client", NatsScopedUserIssuer.ScopedRole.Client, ClientId: "c1"));

        string tampered = issued.Jwt[..^2] + (issued.Jwt[^2] == 'A' ? "BA" : "AA");
        await Assert.That(NatsScopedUserIssuer.DecodeAndVerifyUserClaims(tampered, account.GetPublicKey())).IsNull();
        await Assert.That(NatsScopedUserIssuer.DecodeAndVerifyUserClaims(issued.Jwt, otherAccount.GetPublicKey())).IsNull();
    }

    [Test]
    public async Task ScopedUserIssuer_Grants_Inbox_Publish_Only_To_Governor()
    {
        using KeyPair account = KeyPair.CreatePair(PrefixByte.Account);
        using KeyPair userKey = KeyPair.CreatePair(PrefixByte.User);
        NatsScopedUserIssuer issuer = new(account, new SubjectRegistry("ag"));

        NatsScopedUserIssuer.IssuedUserJwt governor = issuer.IssueUserJwt(
            new NatsScopedUserIssuer.ScopedUserRequest(userKey.GetPublicKey(), "gov", NatsScopedUserIssuer.ScopedRole.Governor));
        NatsScopedUserIssuer.IssuedUserJwt gateway = issuer.IssueUserJwt(
            new NatsScopedUserIssuer.ScopedUserRequest(userKey.GetPublicKey(), "gw", NatsScopedUserIssuer.ScopedRole.Gateway));
        NatsScopedUserIssuer.IssuedUserJwt client = issuer.IssueUserJwt(
            new NatsScopedUserIssuer.ScopedUserRequest(userKey.GetPublicKey(), "cli", NatsScopedUserIssuer.ScopedRole.Client, ClientId: "cli-1"));

        await Assert.That(governor.PublishAllow.Contains("ag.inbox.>", StringComparer.Ordinal)).IsTrue();
        await Assert.That(gateway.PublishDeny.Contains("ag.inbox.>", StringComparer.Ordinal)).IsTrue();
        await Assert.That(client.PublishDeny.Contains("ag.inbox.>", StringComparer.Ordinal)).IsTrue();
    }

    [Test]
    public async Task AuthCalloutService_Seals_And_Opens_XKey_Requests_And_Returns_Response_Jwt()
    {
        using KeyPair account = KeyPair.CreatePair(PrefixByte.Account);
        using KeyPair server = KeyPair.CreatePair(PrefixByte.Server);
        using KeyPair user = KeyPair.CreatePair(PrefixByte.User);
        using KeyPair serverXKey = KeyPair.CreatePair(PrefixByte.Curve);
        using KeyPair serviceXKey = KeyPair.CreatePair(PrefixByte.Curve);
        NatsConnection conn = new(NatsOpts.Default);
        await using (conn.ConfigureAwait(false))
        {
            FakeTimeProvider clock = new(BaseTime);
            NatsScopedUserIssuer issuer = new(account, new SubjectRegistry("ag"), timeProvider: clock);
            NatsAuthCalloutService service = new(
                conn,
                issuer,
                (claims, _) => ValueTask.FromResult<NatsScopedUserIssuer.ScopedUserRequest?>(
                    new NatsScopedUserIssuer.ScopedUserRequest(
                        claims.AuthorizationRequest!.UserNKey!,
                        "worker-x",
                        NatsScopedUserIssuer.ScopedRole.Worker,
                        WorkerId: new WorkerId("wx"))),
                encryptionKeyPair: serviceXKey);
            await using (service.ConfigureAwait(false))
            {
                string reqJwt = CreateSignedAuthRequestJwt(server, user, serverXKey.GetPublicKey());
                byte[] sealedReq = serverXKey.Seal(Encoding.UTF8.GetBytes(reqJwt), serviceXKey.GetPublicKey());

                byte[]? sealedResp = await service.ProcessRequestAsync(sealedReq, serverXKey.GetPublicKey()).ConfigureAwait(false);
                await Assert.That(sealedResp).IsNotNull();

                string respJwt = Encoding.UTF8.GetString(serverXKey.Open(sealedResp!, serviceXKey.GetPublicKey()));
                string[] segments = respJwt.Split('.');
                await Assert.That(segments.Length).IsEqualTo(3);

                string payloadJson = Encoding.UTF8.GetString(EncodingUtils.FromBase64UrlEncoded(segments[1]));
                using JsonDocument doc = JsonDocument.Parse(payloadJson);
                await Assert.That(doc.RootElement.GetProperty("aud"u8).GetString()).IsEqualTo(server.GetPublicKey());
                string issuedUserJwt = doc.RootElement.GetProperty("nats"u8).GetProperty("jwt"u8).GetString()!;

                AuthCalloutUserClaims? decodedUser = NatsScopedUserIssuer.DecodeAndVerifyUserClaims(issuedUserJwt, account.GetPublicKey());
                await Assert.That(decodedUser).IsNotNull();
                await Assert.That(decodedUser!.Subject).IsEqualTo(user.GetPublicKey());
            }
        }
    }

    [Test]
    public async Task AuthCalloutService_Silently_Drops_Unauthorized_And_Invalid_Requests()
    {
        using KeyPair account = KeyPair.CreatePair(PrefixByte.Account);
        using KeyPair server = KeyPair.CreatePair(PrefixByte.Server);
        using KeyPair user = KeyPair.CreatePair(PrefixByte.User);
        using KeyPair wrongUser = KeyPair.CreatePair(PrefixByte.User);
        using KeyPair serverXKey = KeyPair.CreatePair(PrefixByte.Curve);
        using KeyPair otherXKey = KeyPair.CreatePair(PrefixByte.Curve);
        using KeyPair serviceXKey = KeyPair.CreatePair(PrefixByte.Curve);
        NatsConnection conn = new(NatsOpts.Default);
        await using (conn.ConfigureAwait(false))
        {
            List<string> drops = [];
            NatsScopedUserIssuer issuer = new(account, new SubjectRegistry("ag"));
            NatsAuthCalloutService denyService = new(
                conn,
                issuer,
                (claims, _) => string.Equals(claims.AuthorizationRequest?.ConnectOptions?.Name, "throw", StringComparison.Ordinal)
                    ? throw new InvalidOperationException("boom")
                    : string.Equals(claims.AuthorizationRequest?.ConnectOptions?.Name, "mismatch", StringComparison.Ordinal)
                        ? ValueTask.FromResult<NatsScopedUserIssuer.ScopedUserRequest?>(
                            new NatsScopedUserIssuer.ScopedUserRequest(wrongUser.GetPublicKey(), "bad", NatsScopedUserIssuer.ScopedRole.Governor))
                        : ValueTask.FromResult<NatsScopedUserIssuer.ScopedUserRequest?>(null),
                encryptionKeyPair: serviceXKey,
                onSilentlyDropped: reason => drops.Add(reason));
            await using (denyService.ConfigureAwait(false))
            {
                string unauthJwt = CreateSignedAuthRequestJwt(server, user, serverXKey.GetPublicKey(), clientName: "unauth");
                byte[]? unauthResp = await denyService.ProcessRequestAsync(Encoding.UTF8.GetBytes(unauthJwt), serverXKey: null).ConfigureAwait(false);
                await Assert.That(unauthResp).IsNull();

                string throwJwt = CreateSignedAuthRequestJwt(server, user, serverXKey.GetPublicKey(), clientName: "throw");
                await Assert.That(await denyService.ProcessRequestAsync(Encoding.UTF8.GetBytes(throwJwt), serverXKey: null).ConfigureAwait(false)).IsNull();

                string mismatchJwt = CreateSignedAuthRequestJwt(server, user, serverXKey.GetPublicKey(), clientName: "mismatch");
                await Assert.That(await denyService.ProcessRequestAsync(Encoding.UTF8.GetBytes(mismatchJwt), serverXKey: null).ConfigureAwait(false)).IsNull();

                byte[] wrongSealed = otherXKey.Seal(Encoding.UTF8.GetBytes(unauthJwt), serviceXKey.GetPublicKey());
                await Assert.That(await denyService.ProcessRequestAsync(wrongSealed, otherXKey.GetPublicKey()).ConfigureAwait(false)).IsNull();

                byte[] badCiphertext = serverXKey.Seal(Encoding.UTF8.GetBytes(unauthJwt), serviceXKey.GetPublicKey());
                await Assert.That(await denyService.ProcessRequestAsync(badCiphertext, otherXKey.GetPublicKey()).ConfigureAwait(false)).IsNull();

                await Assert.That(drops.Count).IsEqualTo(5);
            }
        }
    }

    [Test]
    public async Task EdgeLeafProvisioner_Builds_Mirrors_And_WorkQueue_Sources()
    {
        NatsFabricOptions options = new()
        {
            SubjectPrefix = "ag",
            JetStreamDomain = "edge_mac01",
            Storage = StreamStorage.File,
            Replicas = 1,
        };
        SubjectRegistry subjects = new(options);
        NatsEdgeLeafProvisioner provisioner = new(
            options,
            subjects,
            new NatsEdgeLeafProvisioner.EdgeLeafOptions
            {
                LeafNodeId = "mac-01",
                HubDomain = "hub",
                SkipPrimaryStreamCreation = true,
                MirrorWorkQueue = true,
            });

        await Assert.That(provisioner.SkipPrimaryStreamCreation).IsTrue();
        await Assert.That(provisioner.EffectiveArtifactsBucket).IsEqualTo("AG_ARTIFACTS_mac-01");

        NatsKVConfig kvMirror = provisioner.BuildCapabilitiesMirrorKvConfig();
        await Assert.That(kvMirror.Mirror).IsNotNull();
        await Assert.That(kvMirror.Mirror!.Name).IsEqualTo("KV_AG_CAPABILITIES");
        await Assert.That(kvMirror.Mirror.Domain).IsEqualTo("hub");

        StreamConfig objMirror = provisioner.BuildArtifactsMirrorStreamConfig();
        await Assert.That(objMirror.Name).IsEqualTo("OBJ_AG_ARTIFACTS_mac-01");
        await Assert.That(objMirror.MirrorDirect).IsTrue();
        await Assert.That(objMirror.Mirror!.Name).IsEqualTo("OBJ_AG_ARTIFACTS");
        await Assert.That(objMirror.Subjects is null || objMirror.Subjects.Count == 0).IsTrue();

        StreamConfig wqSource = provisioner.BuildWorkQueueSourceStreamConfig(
            ["ag.fx.host.mac-01.*"],
            [new SubjectTransform { Src = "ag.fx.host.mac-01.*", Dest = "edge.fx.host.mac-01.*" }]);
        await Assert.That(wqSource.Retention).IsEqualTo(StreamConfigRetention.Workqueue);
        await Assert.That(wqSource.Sources!.Count).IsEqualTo(1);
    }

    [Test]
    public async Task EdgeLeafProvisioner_Builds_Canary_Mappings_And_Validates_Domains()
    {
        NatsFabricOptions options = new()
        {
            SubjectPrefix = "ag",
            JetStreamDomain = "edge_mac01",
            Storage = StreamStorage.File,
            Replicas = 1,
        };
        SubjectRegistry subjects = new(options);
        NatsEdgeLeafProvisioner provisioner = new(
            options,
            subjects,
            new NatsEdgeLeafProvisioner.EdgeLeafOptions
            {
                LeafNodeId = "mac-01",
                HubDomain = "hub",
            });

        IReadOnlyList<NatsEdgeLeafProvisioner.CanarySubjectMapping> mappings =
            NatsEdgeLeafProvisioner.BuildCanaryMappings("canary", 15, ["ag.fx.pool.prod.linux.codex.p1"]);
        await Assert.That(mappings[0].Targets.Count).IsEqualTo(2);
        await Assert.That(mappings[0].Targets[0].WeightPercent).IsEqualTo(85);
        await Assert.That(mappings[0].Targets[1].DestinationSubject).IsEqualTo("canary.ag.fx.pool.prod.linux.codex.p1");
        await Assert.That(mappings[0].Targets[1].WeightPercent).IsEqualTo(15);

        string snippet = provisioner.BuildLeafServerConfigSnippet(mappings);
        await Assert.That(snippet.Contains("domain: \"edge_mac01\"")).IsTrue();
        await Assert.That(snippet.Contains("compression: off")).IsTrue();
        await Assert.That(snippet.Contains("weight: 15%")).IsTrue();

        await Assert.That(() => NatsEdgeLeafProvisioner.BuildCanaryMappings("canary", 101, ["ag.fx.>"]))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new NatsEdgeLeafProvisioner(
                options,
                subjects,
                new NatsEdgeLeafProvisioner.EdgeLeafOptions
                {
                    LeafNodeId = "bad",
                    HubDomain = "hub",
                    HubJsApiPrefix = "$JS.hub.API",
                }))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ContentDefinedChunker_Is_Deterministic_And_Resyncs_After_Prefix_Insertion()
    {
        ContentDefinedWorkspaceChunker chunker = new(
            minChunkSize: 256,
            targetAvgChunkSize: 1024,
            maxChunkSize: 4096);

        byte[] original = CreateDeterministicBytes(32 * 1024, seed: 42);
        byte[] inserted = new byte[original.Length + 17];
        inserted.AsSpan(0, 17).Fill(0x5A);
        original.CopyTo(inserted.AsSpan(17));

        IReadOnlyList<ContentDefinedWorkspaceChunker.ChunkDescriptor> first = chunker.ChunkBytes(original);
        IReadOnlyList<ContentDefinedWorkspaceChunker.ChunkDescriptor> second = chunker.ChunkBytes(original);
        IReadOnlyList<ContentDefinedWorkspaceChunker.ChunkDescriptor> shifted = chunker.ChunkBytes(inserted);

        await Assert.That(first.Count).IsEqualTo(second.Count);
        await Assert.That(first.Sum(static c => c.Length)).IsEqualTo(original.Length);
        for (int i = 0; i < first.Count; i++)
        {
            await Assert.That(first[i]).IsEqualTo(second[i]);
        }

        HashSet<string> originalHashes = first.Select(static c => c.Sha256).ToHashSet(StringComparer.Ordinal);
        int reusedChunks = shifted.Count(c => originalHashes.Contains(c.Sha256));
        await Assert.That(reusedChunks).IsGreaterThan(first.Count / 2);
    }

    [Test]
    public async Task ContentDefinedChunker_Blocks_Snapshot_On_UrlSecrets()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"agentsdk-m12-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            string secretUrl = "https://builder:" + "s3cr3tpass" + "@example.com/org/repo.git";
            string secretFile = Path.Combine(tempRoot, "config.txt");
            await File.WriteAllTextAsync(secretFile, $"origin={secretUrl}\n").ConfigureAwait(false);

            ContentDefinedWorkspaceChunker chunker = new(minChunkSize: 128, targetAvgChunkSize: 512, maxChunkSize: 2048);
            IReadOnlyList<ContentDefinedWorkspaceChunker.SecretScanFinding> findings =
                ContentDefinedWorkspaceChunker.ScanForSecrets(tempRoot);
            await Assert.That(findings.Count).IsEqualTo(1);
            await Assert.That(findings[0].RedactedPreview.Contains("s3cr3tpass")).IsFalse();
            await Assert.That(() => chunker.CreateManifest(tempRoot)).Throws<InvalidOperationException>();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Test]
    public async Task ContentDefinedChunker_Captures_Mtime_And_Verifies_Restored_Manifest()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"agentsdk-m12-chunk-{Guid.NewGuid():N}");
        string restoredRoot = Path.Combine(Path.GetTempPath(), $"agentsdk-m12-restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(restoredRoot);

        try
        {
            ContentDefinedWorkspaceChunker chunker = new(minChunkSize: 128, targetAvgChunkSize: 512, maxChunkSize: 2048);
            string cleanFile = Path.Combine(tempRoot, "payload.bin");
            byte[] payload = CreateDeterministicBytes(8192, seed: 7);
            await File.WriteAllBytesAsync(cleanFile, payload).ConfigureAwait(false);
            long targetMtimeNs = (BaseTime.Ticks - DateTime.UnixEpoch.Ticks) * 100L;
            ContentDefinedWorkspaceChunker.ApplyMtimeNanoseconds(cleanFile, targetMtimeNs);

            ContentDefinedWorkspaceChunker.WorkspaceManifest manifest = chunker.CreateManifest(tempRoot);
            await Assert.That(manifest.Files.Count).IsEqualTo(1);
            await Assert.That(manifest.Files[0].MtimeUnixNanoseconds).IsEqualTo(targetMtimeNs);

            string restoredFile = Path.Combine(restoredRoot, "payload.bin");
            await File.WriteAllBytesAsync(restoredFile, payload).ConfigureAwait(false);
            ContentDefinedWorkspaceChunker.ApplyMtimeNanoseconds(restoredFile, targetMtimeNs);

            await Assert.That(chunker.VerifyRestoredWorkspace(restoredRoot, manifest).IsValid).IsTrue();

            payload[100] ^= 0xFF;
            await File.WriteAllBytesAsync(restoredFile, payload).ConfigureAwait(false);
            ContentDefinedWorkspaceChunker.ManifestVerificationResult tampered =
                chunker.VerifyRestoredWorkspace(restoredRoot, manifest, verifyMtime: false);
            await Assert.That(tampered.IsValid).IsFalse();
            await Assert.That(tampered.Issues.Any(static i =>
                i.Kind == ContentDefinedWorkspaceChunker.VerificationIssueKind.ContentHashMismatch)).IsTrue();
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }

            if (Directory.Exists(restoredRoot))
            {
                Directory.Delete(restoredRoot, recursive: true);
            }
        }
    }

    [Test]
    public async Task HierarchicalTriage_Enforces_Thresholds_And_OrderBias_Detection()
    {
        HierarchicalTriageClassifier classifier = new(new FakeTimeProvider(BaseTime), biasTolerance: 0.15);

        await Assert.That(HierarchicalTriageClassifier.ClassifyThreshold(0.81))
            .IsEqualTo(HierarchicalTriageClassifier.ThresholdDecision.Accept);
        await Assert.That(HierarchicalTriageClassifier.ClassifyThreshold(0.80))
            .IsEqualTo(HierarchicalTriageClassifier.ThresholdDecision.UnknownEscalate);
        await Assert.That(HierarchicalTriageClassifier.ClassifyThreshold(0.20))
            .IsEqualTo(HierarchicalTriageClassifier.ThresholdDecision.UnknownEscalate);
        await Assert.That(HierarchicalTriageClassifier.ClassifyThreshold(0.19))
            .IsEqualTo(HierarchicalTriageClassifier.ThresholdDecision.Absent);
        await Assert.That(() => HierarchicalTriageClassifier.ClassifyThreshold(double.NaN))
            .Throws<ArgumentOutOfRangeException>();

        HierarchicalTriageClassifier.TriageResult biased = classifier.Evaluate(
            "eval-bias",
            new HierarchicalTriageClassifier.TriageEvaluation(0.91, "security", 0.89),
            new HierarchicalTriageClassifier.TriageEvaluation(0.90, "perf", 0.88));
        await Assert.That(biased.RequiresEscalation).IsTrue();
        await Assert.That(biased.OrderBias!.HasOrderBias).IsTrue();
        await Assert.That(biased.SelectedCategory).IsNull();

        HierarchicalTriageClassifier.TriageResult absent = classifier.Evaluate(
            "eval-absent",
            new HierarchicalTriageClassifier.TriageEvaluation(0.10, "security", 0.99));
        await Assert.That(absent.PresenceDecision).IsEqualTo(HierarchicalTriageClassifier.ThresholdDecision.Absent);
        await Assert.That(absent.CategoryDecision).IsNull();
        await Assert.That(absent.RequiresEscalation).IsFalse();
    }

    [Test]
    public async Task HierarchicalTriage_Scrubs_PromptHistory_And_Captures_Feedback_Labels()
    {
        FakeTimeProvider clock = new(BaseTime);
        HierarchicalTriageClassifier classifier = new(clock, biasTolerance: 0.15);
        string syntheticKey = "sk-" + "test1234567890abcdef1234";

        HierarchicalTriageClassifier.TriageResult accepted = classifier.Evaluate(
            "eval-accept",
            new HierarchicalTriageClassifier.TriageEvaluation(0.92, "security", 0.88),
            new HierarchicalTriageClassifier.TriageEvaluation(0.90, "security", 0.85),
            [$"Header key={syntheticKey}"]);

        await Assert.That(accepted.PresenceDecision).IsEqualTo(HierarchicalTriageClassifier.ThresholdDecision.Accept);
        await Assert.That(accepted.SelectedCategory).IsEqualTo("security");
        await Assert.That(accepted.RequiresEscalation).IsFalse();
        await Assert.That(accepted.ScrubbedPromptHistory.RedactedEntryCount).IsEqualTo(1);
        await Assert.That(accepted.ScrubbedPromptHistory.Entries[0].Contains(syntheticKey)).IsFalse();

        HierarchicalTriageClassifier.TriageFeedbackLabel changeLabel = classifier.RecordFeedback(
            accepted,
            HierarchicalTriageClassifier.HumanFeedbackAction.Change,
            correctedCategory: "reliability",
            rationale: $"Seen with token={syntheticKey}");
        await Assert.That(changeLabel.CorrectedCategory).IsEqualTo("reliability");
        await Assert.That(changeLabel.RecordedAtUtc).IsEqualTo(BaseTime);
        await Assert.That(changeLabel.Rationale!.Contains(syntheticKey)).IsFalse();

        await Assert.That(() => classifier.RecordFeedback(accepted, HierarchicalTriageClassifier.HumanFeedbackAction.Change))
            .Throws<ArgumentException>();
        await Assert.That(() => classifier.RecordFeedback(accepted, HierarchicalTriageClassifier.HumanFeedbackAction.Accept, "other"))
            .Throws<ArgumentException>();
    }

    private static string CreateSignedAuthRequestJwt(
        KeyPair server,
        KeyPair user,
        string serverXKey,
        string clientName = "worker-test")
    {
        NatsAuthorizationRequestClaims req = NatsJwt.NewAuthorizationRequestClaims(server.GetPublicKey());
        req.AuthorizationRequest.UserNKey = user.GetPublicKey();
        req.AuthorizationRequest.NatsServer = new NatsServerId
        {
            Id = server.GetPublicKey(),
            Name = "test-server",
            XKey = serverXKey,
        };
        req.AuthorizationRequest.NatsConnectOptions = new NatsConnectOptions
        {
            Name = clientName,
        };
        return NatsJwt.EncodeAuthorizationRequestClaims(req, server, BaseTime);
    }

    private static byte[] CreateDeterministicBytes(int length, ulong seed)
    {
        byte[] buffer = new byte[length];
        ulong state = seed;
        for (int i = 0; i < buffer.Length; i++)
        {
            state = (state * 6364136223846793005UL) + 1442695040888963407UL;
            buffer[i] = (byte)(state >> 32);
        }

        return buffer;
    }
}
