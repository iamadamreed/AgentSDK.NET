using System.Net;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Prompts;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Mcp;
using AgentSdk.Session.Storage;
using AgentSdk.Testing;
using AgentSdk.WorkQueue.Governance;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class M12AutonomyLessonsAndSkillProbeTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 25, 0, 45, 0, TimeSpan.Zero);
    private static readonly byte[] ValidSigningKey = Encoding.UTF8.GetBytes("test-hmac-signing-key-32-bytes!!");
    private static readonly byte[] WrongSigningKey = Encoding.UTF8.GetBytes("wrong-hmac-signing-key-32-bytes!");

    [Test]
    public async Task GovernorPolicy_Defaults_FailClosed_For_Autonomy_And_PeerMessaging()
    {
        GovernorPolicy defaults = new();
        await Assert.That(defaults.AllowAutonomousApproval).IsFalse();
        await Assert.That(defaults.AllowedPeerSlugs).IsNull();

        AgentGovernor defaultGov = new(defaults);
        AgentPackage sender = CreateAgent("coordinator", AgentProviderId.Claude);
        GovernedEnvelope msg = CreateEnvelope("run-1", "s-1", "coordinator", "s-2", "worker", hopCount: 1);

        GovernanceDecision peerNull = defaultGov.AuthorizeMessage(msg, sender);
        await Assert.That(peerNull.Allowed).IsFalse();
        await Assert.That(peerNull.DenialReason!).Contains("roster ACL", StringComparison.Ordinal);

        AgentGovernor emptyAclGov = new(new GovernorPolicy
        {
            AllowedPeerSlugs = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal),
        });
        await Assert.That(emptyAclGov.AuthorizeMessage(msg, sender).Allowed).IsFalse();

        GovernanceDecision autonomousDenied = defaultGov.AuthorizeAutonomousApproval("deploy-prod");
        await Assert.That(autonomousDenied.Allowed).IsFalse();
        await Assert.That(autonomousDenied.DenialReason!).Contains("proposal", StringComparison.OrdinalIgnoreCase);

        AgentGovernor optedInGov = new(new GovernorPolicy
        {
            AllowAutonomousApproval = true,
            AllowedPeerSlugs = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
            {
                ["coordinator"] = new HashSet<string>(["worker"], StringComparer.Ordinal),
            },
        });
        await Assert.That(optedInGov.AuthorizeAutonomousApproval("deploy-prod").Allowed).IsTrue();
        await Assert.That(optedInGov.AuthorizeMessage(msg, sender).Allowed).IsTrue();
    }

    [Test]
    public async Task ResetHopCountForStageOrHumanAuthorized_Enforces_Token_Verification()
    {
        FakeTimeProvider time = new(BaseTime);
        RunId runId = new("run-auth-1");
        SessionId sessionId = new("sess-auth-1");
        GovernedEnvelope envelope = CreateEnvelope(runId.Value, sessionId.Value, "coordinator", "sess-2", "worker", hopCount: 5);

        GovernanceAuthToken validToken = GovernanceAuthToken.Issue(
            runId, sessionId, GovernanceAuthToken.HumanIssuer, BaseTime.AddMinutes(5), ValidSigningKey);
        GovernedEnvelope reset = AgentGovernor.ResetHopCountForStageOrHumanAuthorized(
            envelope, validToken, ValidSigningKey, time);
        await Assert.That(reset.HopCount).IsEqualTo(0);

        GovernanceAuthToken stageToken = GovernanceAuthToken.Issue(
            runId, sessionId, GovernanceAuthToken.StageIssuer, BaseTime.AddMinutes(5), ValidSigningKey);
        await Assert.That(AgentGovernor.ResetHopCountForStageOrHumanAuthorized(envelope, stageToken, ValidSigningKey, time).HopCount)
            .IsEqualTo(0);

        await Assert.That(() => AgentGovernor.ResetHopCountForStageOrHumanAuthorized(envelope, null, ValidSigningKey, time))
            .ThrowsExactly<GovernanceViolationException>();

        GovernanceAuthToken wrongRun = GovernanceAuthToken.Issue(
            new RunId("run-other"), sessionId, GovernanceAuthToken.HumanIssuer, BaseTime.AddMinutes(5), ValidSigningKey);
        await Assert.That(() => AgentGovernor.ResetHopCountForStageOrHumanAuthorized(envelope, wrongRun, ValidSigningKey, time))
            .ThrowsExactly<GovernanceViolationException>();

        GovernanceAuthToken wrongSession = GovernanceAuthToken.Issue(
            runId, new SessionId("sess-other"), GovernanceAuthToken.HumanIssuer, BaseTime.AddMinutes(5), ValidSigningKey);
        await Assert.That(() => AgentGovernor.ResetHopCountForStageOrHumanAuthorized(envelope, wrongSession, ValidSigningKey, time))
            .ThrowsExactly<GovernanceViolationException>();

        GovernanceAuthToken forgedSig = validToken with { Signature = "AAAA" };
        await Assert.That(() => AgentGovernor.ResetHopCountForStageOrHumanAuthorized(envelope, forgedSig, ValidSigningKey, time))
            .ThrowsExactly<GovernanceViolationException>();

        await Assert.That(() => AgentGovernor.ResetHopCountForStageOrHumanAuthorized(envelope, validToken, WrongSigningKey, time))
            .ThrowsExactly<GovernanceViolationException>();

        GovernanceAuthToken badIssuer = GovernanceAuthToken.Issue(
            runId, sessionId, "untrusted-agent", BaseTime.AddMinutes(5), ValidSigningKey);
        await Assert.That(() => AgentGovernor.ResetHopCountForStageOrHumanAuthorized(envelope, badIssuer, ValidSigningKey, time))
            .ThrowsExactly<GovernanceViolationException>();

        time.Advance(TimeSpan.FromMinutes(10));
        await Assert.That(() => AgentGovernor.ResetHopCountForStageOrHumanAuthorized(envelope, validToken, ValidSigningKey, time))
            .ThrowsExactly<GovernanceViolationException>();
    }

    [Test]
    public async Task SkillStatusProbeRunner_Executes_Argv_Directly_And_Redacts_Secrets()
    {
        List<(string Exe, string[] Args)> captured = [];
        SkillStatusProbeRunner runner = new((exe, args, _) =>
        {
            captured.Add((exe, [.. args]));
            string fakeSecret = string.Concat("sk-", new string('a', 24));
            return Task.FromResult((0, $"ok token={fakeSecret} Bearer eyJhbGciOiJIUzI1NiJ9"));
        });

        string[] dangerousArgs = ["$(echo pwned)", "a; rm -rf /"];
        SkillStatusProbe probeZ = new("z-probe", "git", dangerousArgs);
        SkillStatusProbe probeA = new("a-probe", "dotnet", ["--info"]);

        IReadOnlyList<SkillStatusProbeRunner.ProbeResult> results = await runner.RunAllAsync([probeZ, probeA]).ConfigureAwait(false);
        await Assert.That(results.Count).IsEqualTo(2);
        await Assert.That(results[0].Name).IsEqualTo("a-probe");
        await Assert.That(results[1].Name).IsEqualTo("z-probe");
        await Assert.That(results[1].Succeeded).IsTrue();
        await Assert.That(results[1].Output).DoesNotContain("eyJhbGciOiJIUzI1NiJ9", StringComparison.Ordinal);
        await Assert.That(results[1].Output).Contains("[REDACTED]", StringComparison.Ordinal);

        await Assert.That(captured[1].Exe).IsEqualTo("git");
        await Assert.That(captured[1].Args[0]).IsEqualTo("$(echo pwned)");
        await Assert.That(captured[1].Args[1]).IsEqualTo("a; rm -rf /");
    }

    [Test]
    public async Task SkillStatusProbeRunner_Enforces_Truncation_Timeout_And_Validation()
    {
        SkillStatusProbeRunner truncatingRunner = new(
            (_, _, _) => Task.FromResult((0, new string('x', 500))),
            maxOutputChars: 64);
        SkillStatusProbeRunner.ProbeResult truncated = await truncatingRunner
            .RunAsync(new SkillStatusProbe("long", "tool", []))
            .ConfigureAwait(false);
        await Assert.That(truncated.WasTruncated).IsTrue();
        await Assert.That(truncated.Output.Length).IsEqualTo(64);
        await Assert.That(truncated.Output).EndsWith("...[truncated]", StringComparison.Ordinal);

        FakeTimeProvider fakeTime = new(BaseTime);
        SkillStatusProbeRunner timeoutRunner = new(
            static async (_, _, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                return (0, string.Empty);
            },
            defaultTimeout: TimeSpan.FromSeconds(2),
            timeProvider: fakeTime);
        Task<SkillStatusProbeRunner.ProbeResult> pending = timeoutRunner
            .RunAsync(new SkillStatusProbe("hang", "tool", []));
        fakeTime.Advance(TimeSpan.FromSeconds(3));
#pragma warning disable VSTHRD003 // Awaiting probe started in this test after advancing fake clock.
        SkillStatusProbeRunner.ProbeResult timedOut = await pending.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        await Assert.That(timedOut.TimedOut).IsTrue();
        await Assert.That(timedOut.Succeeded).IsFalse();
        await Assert.That(timedOut.ExitCode).IsNull();

        bool invoked = false;
        SkillStatusProbeRunner validatingRunner = new((_, _, _) =>
        {
            invoked = true;
            return Task.FromResult((0, "ok"));
        });
        SkillStatusProbeRunner.ProbeResult invalid = await validatingRunner
            .RunAsync(new SkillStatusProbe("bad", "tool", ["ok", "bad\0arg"]))
            .ConfigureAwait(false);
        await Assert.That(invalid.Succeeded).IsFalse();
        await Assert.That(invoked).IsFalse();
    }

    [Test]
    public async Task TailContextInjector_Preserves_SystemPrompt_And_Enforces_Budget()
    {
        const string frozenSystemPrompt = "You are a deterministic coding agent.\nNever mutate this prefix.";
        byte[] expectedBytes = Encoding.UTF8.GetBytes(frozenSystemPrompt);

        List<SkillStatusProbeRunner.ProbeResult> probes =
        [
            new("z-status", true, 0, "clean"),
            new("a-status", true, 0, "ready"),
        ];
        List<TailContextInjector.LessonSnippet> lessons =
        [
            new("l-2", "Use ConfigureAwait(false) in library code.", ["async"]),
            new("l-1", "Never interpolate shell arguments.", ["shell", "process"]),
            new("l-unmatched", "Database migration rule.", ["sql"]),
        ];

        TailContextInjector.TailContextResult matched = TailContextInjector.Build(
            frozenSystemPrompt,
            "Fix this ASYNC shell execution helper",
            probes,
            lessons);

        await Assert.That(ReferenceEquals(matched.SystemPromptSnapshot, frozenSystemPrompt)).IsTrue();
        await Assert.That(Encoding.UTF8.GetBytes(matched.SystemPromptSnapshot).SequenceEqual(expectedBytes)).IsTrue();
        await Assert.That(matched.IncludedProbeNames.SequenceEqual(["a-status", "z-status"], StringComparer.Ordinal)).IsTrue();
        await Assert.That(matched.IncludedLessonIds.SequenceEqual(["l-1", "l-2"], StringComparer.Ordinal)).IsTrue();
        await Assert.That(matched.EstimatedTokens).IsLessThanOrEqualTo(TailContextInjector.DefaultMaxTokens);

        List<TailContextInjector.LessonSnippet> hugeLessons =
        [
            new("big-1", new string('A', 4000), ["big"]),
            new("big-2", new string('B', 4000), ["big"]),
            new("big-3", new string('C', 4000), ["big"]),
        ];
        TailContextInjector.TailContextResult budgeted = TailContextInjector.Build(
            frozenSystemPrompt, "big task", probes, hugeLessons);
        await Assert.That(budgeted.WasTruncated).IsTrue();
        await Assert.That(budgeted.AppendedTurnTail.Length).IsLessThanOrEqualTo(TailContextInjector.DefaultMaxChars);
        await Assert.That(budgeted.EstimatedTokens).IsLessThanOrEqualTo(TailContextInjector.DefaultMaxTokens);
        await Assert.That(Encoding.UTF8.GetBytes(budgeted.SystemPromptSnapshot).SequenceEqual(expectedBytes)).IsTrue();

        await Assert.That(() => TailContextInjector.Build(frozenSystemPrompt, "x", maxTokens: 1501))
            .ThrowsExactly<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task WorkerMcpServer_Exposes_IMcpStatusProvider_And_Sorted_McpStatus_Tool()
    {
        WorkerMcpServer server = new();
        try
        {
            await Assert.That(((IMcpStatusProvider)server).GetStatus().IsRunning).IsFalse();
            await server.StartAsync().ConfigureAwait(false);

            SessionMcpBinding diagBinding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = new SessionId("sess-diag"),
                AgentSlug = "ops",
                GrantedToolPacks = new HashSet<string>(
                    [WorkerMcpServer.ArtifactsPack, WorkerMcpServer.DiagnosticsPack],
                    StringComparer.Ordinal),
                UpstreamServers =
                [
                    new McpGatewayUpstream { Name = "zeta", Transport = McpTransportKind.StreamableHttp, Endpoint = new Uri("https://example.invalid/z") },
                    new McpGatewayUpstream { Name = "alpha", Transport = McpTransportKind.StreamableHttp, Endpoint = new Uri("https://example.invalid/a") },
                ],
            });

            using HttpClient client = new();
            await VerifyMcpStatusToolAsync(client, diagBinding.WorkerMcpUri).ConfigureAwait(false);

            SessionMcpBinding limitedBinding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = new SessionId("sess-limited"),
                GrantedToolPacks = new HashSet<string>([WorkerMcpServer.ArtifactsPack], StringComparer.Ordinal),
            });
            string deniedBody = await PostRpcAsync(
                client,
                limitedBinding.WorkerMcpUri,
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"mcp_status","arguments":{}}}""").ConfigureAwait(false);
            using (JsonDocument deniedDoc = JsonDocument.Parse(deniedBody))
            {
                await Assert.That(deniedDoc.RootElement.TryGetProperty("error", out _)).IsTrue();
            }

            await Assert.That(server.RevokeSession(diagBinding.Token)).IsTrue();
            await Assert.That(server.RevokeSession(limitedBinding.Token)).IsTrue();
            await Assert.That(((IMcpStatusProvider)server).GetStatus().ActiveSessionCount).IsEqualTo(0);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task VerifyMcpStatusToolAsync(HttpClient client, Uri uri)
    {
        string listBody = await PostRpcAsync(client, uri, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""")
            .ConfigureAwait(false);
        using (JsonDocument listDoc = JsonDocument.Parse(listBody))
        {
            List<string> names = [.. listDoc.RootElement.GetProperty("result").GetProperty("tools")
                .EnumerateArray().Select(static t => t.GetProperty("name").GetString()!)];
            List<string> sorted = [.. names.OrderBy(static n => n, StringComparer.Ordinal)];
            await Assert.That(names.SequenceEqual(sorted, StringComparer.Ordinal)).IsTrue();
            await Assert.That(names).Contains("mcp_status");
        }

        string callBody = await PostRpcAsync(
            client,
            uri,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"mcp_status","arguments":{}}}""").ConfigureAwait(false);
        using (JsonDocument callDoc = JsonDocument.Parse(callBody))
        {
            string innerJson = callDoc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            using JsonDocument statusDoc = JsonDocument.Parse(innerJson);
            JsonElement root = statusDoc.RootElement;
            await Assert.That(root.GetProperty("isRunning").GetBoolean()).IsTrue();
            await Assert.That(root.GetProperty("protocolVersion").GetString()).IsEqualTo(WorkerMcpServer.ProtocolVersion);
            await Assert.That(root.GetProperty("activeSessionCount").GetInt32()).IsEqualTo(1);
            List<string> upstreams = [.. root.GetProperty("registeredUpstreamNames").EnumerateArray().Select(static e => e.GetString()!)];
            await Assert.That(upstreams.SequenceEqual(["alpha", "zeta"], StringComparer.Ordinal)).IsTrue();
        }
    }

    [Test]
    public async Task DirectAgentClient_AttachSessionAsync_Rematerializes_Missing_ConfigDirectory()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), string.Concat("agentsdk-m12-", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(tempRoot);
        try
        {
            DirectAgentClientOptions options = CreateRematerializationOptions(tempRoot);
            SessionId sessionId;
            DirectAgentClient client1 = new(options);
            await using (client1.ConfigureAwait(false))
            {
                IAgentSession created = await client1.CreateSessionAsync(new AgentSessionOptions
                {
                    Agent = "remat-agent",
                    WorkingDirectory = tempRoot,
                }).ConfigureAwait(false);
                sessionId = created.Id;
            }

            string configDir = Path.Combine(tempRoot, sessionId.Value, "config");
            Directory.Delete(configDir, recursive: true);
            await Assert.That(Directory.Exists(configDir)).IsFalse();

            DirectAgentClient client2 = new(options);
            await using (client2.ConfigureAwait(false))
            {
                IAgentSession attached = await client2.AttachSessionAsync(sessionId).ConfigureAwait(false);
                await Assert.That(attached.Id).IsEqualTo(sessionId);
                await Assert.That(Directory.Exists(configDir)).IsTrue();
                await Assert.That(Directory.EnumerateFileSystemEntries(configDir, "*", SearchOption.AllDirectories).Any()).IsTrue();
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

    private static DirectAgentClientOptions CreateRematerializationOptions(string tempRoot)
    {
        InMemorySessionStore store = new();
        InMemoryCapabilityRegistry registry = new();
        registry.RegisterSkill(new SkillPackage
        {
            Name = "sample-skill",
            Version = "1.0.0",
            Description = "Sample skill for rematerialization.",
            BodyMarkdown = "# Sample Skill\n",
        });
        registry.RegisterAgent(CreateAgent("remat-agent", AgentProviderId.Claude, skills: ["sample-skill"]));
        FakeTimeProvider time = new(BaseTime);
        return new DirectAgentClientOptions
        {
            CapabilityRegistry = registry,
            Drivers = [new InMemoryHarnessDriver(AgentProviderId.Claude)],
            ProcessHost = new FakeProcessHost(time, static _ => new FakeProcessSessionScript()),
            Journal = store,
            Registry = store,
            SessionStateRootDirectory = tempRoot,
            DefaultWorkingDirectory = tempRoot,
            TimeProvider = time,
        };
    }

    private static async Task<string> PostRpcAsync(HttpClient client, Uri endpoint, string json)
    {
        using StringContent content = new(json, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(endpoint, content).ConfigureAwait(false);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    private static AgentPackage CreateAgent(
        string slug,
        AgentProviderId provider,
        IReadOnlyList<string>? skills = null) => new()
        {
            Slug = slug,
            Version = "1.0.0",
            DisplayName = slug,
            Description = $"Test agent {slug}",
            SystemPrompt = $"System prompt for {slug}",
            Model = new ModelIntent(ModelTier.BalancedCoding) { PreferredProvider = provider },
            Tools = new ToolPolicySpec { Allowed = [ToolCapability.FileRead] },
            Skills = skills ?? [],
        };

    private static GovernedEnvelope CreateEnvelope(
        string runId,
        string fromSession,
        string fromSlug,
        string toSession,
        string toSlug,
        int hopCount) => new(
            MessageId: "msg-1",
            RootRunId: new RunId(runId),
            FromSession: new SessionId(fromSession),
            FromAgentSlug: fromSlug,
            ToSession: new SessionId(toSession),
            ToAgentSlug: toSlug,
            Depth: 1,
            HopCount: hopCount,
            RemainingBudgetUsd: 1.0m,
            Content: "payload",
            StampedAtUtc: BaseTime);
}
