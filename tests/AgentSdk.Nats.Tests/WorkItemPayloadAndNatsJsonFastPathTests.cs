using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Hosting.Processes.Rpc;
using AgentSdk.Nats.Mcp;
using AgentSdk.Nats.Orchestration;
using AgentSdk.Nats.Serialization;
using AgentSdk.Worker.Execution;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;
using AgentSdk.WorkQueue.Payloads;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Nats.Tests;

public sealed class WorkItemPayloadAndNatsJsonFastPathTests
{
    [Test]
    public async Task WorkItemPayloadSerializer_RoundTrips_All_Eleven_Payloads()
    {
        SpawnAgentWorkPayload spawn = new("run-1", 1, 0, "coder", "n1", "Fix {bug}", "spawn");
        await Assert.That(WorkItemPayloadSerializer.DeserializeSpawnAgent(WorkItemPayloadSerializer.Serialize(spawn)))
            .IsEqualTo(spawn);

        CancelAgentWorkPayload cancel = new("run-1", 2, 0, "n2", "superseded");
        await Assert.That(WorkItemPayloadSerializer.DeserializeCancelAgent(WorkItemPayloadSerializer.Serialize(cancel)))
            .IsEqualTo(cancel);

        EvaluateGateWorkPayload gate = new("run-1", 3, 1, "ci", "n3");
        await Assert.That(WorkItemPayloadSerializer.DeserializeEvaluateGate(WorkItemPayloadSerializer.Serialize(gate)))
            .IsEqualTo(gate);

        ParkForHumanWorkPayload park = new("run-1", 4, 0, "need-approval", "Deploy to prod?");
        await Assert.That(WorkItemPayloadSerializer.DeserializeParkForHuman(WorkItemPayloadSerializer.Serialize(park)))
            .IsEqualTo(park);

        EscalateWorkPayload escalate = new("run-1", 5, 0, "stuck", "n5");
        await Assert.That(WorkItemPayloadSerializer.DeserializeEscalate(WorkItemPayloadSerializer.Serialize(escalate)))
            .IsEqualTo(escalate);

        CompleteRunWorkPayload complete = new("run-1", 6, 0, "succeeded", "n6");
        await Assert.That(WorkItemPayloadSerializer.DeserializeCompleteRun(WorkItemPayloadSerializer.Serialize(complete)))
            .IsEqualTo(complete);

        await AssertSubagentAndInboxPayloadRoundTripsAsync().ConfigureAwait(false);
    }

    private static async Task AssertSubagentAndInboxPayloadRoundTripsAsync()
    {
        SubagentSpawnWorkPayload subSpawn = new(
            "reviewer", "Check PR", "child-run", "child-sid", "parent-sid", ["art-1", "art-2"], "feat/a", "grp-1");
        SubagentSpawnWorkPayload subSpawnRoundTrip =
            WorkItemPayloadSerializer.DeserializeSubagentSpawn(WorkItemPayloadSerializer.Serialize(subSpawn));
        await Assert.That(subSpawnRoundTrip.Agent).IsEqualTo(subSpawn.Agent);
        await Assert.That(subSpawnRoundTrip.Brief).IsEqualTo(subSpawn.Brief);
        await Assert.That(subSpawnRoundTrip.ChildRunId).IsEqualTo(subSpawn.ChildRunId);
        await Assert.That(subSpawnRoundTrip.ChildSessionId).IsEqualTo(subSpawn.ChildSessionId);
        await Assert.That(subSpawnRoundTrip.ParentSessionId).IsEqualTo(subSpawn.ParentSessionId);
        await Assert.That(subSpawnRoundTrip.ArtifactRefs!).IsEquivalentTo(subSpawn.ArtifactRefs!);
        await Assert.That(subSpawnRoundTrip.Branch).IsEqualTo(subSpawn.Branch);
        await Assert.That(subSpawnRoundTrip.GroupId).IsEqualTo(subSpawn.GroupId);

        SubagentForkWorkPayload subFork = new(
            "alt", "fork-sid", "parent-sid", "Try alternative", ["art-3"], "grp-2");
        SubagentForkWorkPayload subForkRoundTrip =
            WorkItemPayloadSerializer.DeserializeSubagentFork(WorkItemPayloadSerializer.Serialize(subFork));
        await Assert.That(subForkRoundTrip.BranchName).IsEqualTo(subFork.BranchName);
        await Assert.That(subForkRoundTrip.ChildSessionId).IsEqualTo(subFork.ChildSessionId);
        await Assert.That(subForkRoundTrip.ParentSessionId).IsEqualTo(subFork.ParentSessionId);
        await Assert.That(subForkRoundTrip.TaskPrompt).IsEqualTo(subFork.TaskPrompt);
        await Assert.That(subForkRoundTrip.ArtifactRefs!).IsEquivalentTo(subFork.ArtifactRefs!);
        await Assert.That(subForkRoundTrip.GroupId).IsEqualTo(subFork.GroupId);

        SubagentBarrierWakeWorkPayload barrier = new(
            ["f1"], "grp-3", IsEarlyUnreachableWake: true, "quorum", "parent-sid", 2, ["s1"], 3);
        SubagentBarrierWakeWorkPayload barrierRoundTrip =
            WorkItemPayloadSerializer.DeserializeSubagentBarrierWake(WorkItemPayloadSerializer.Serialize(barrier));
        await Assert.That(barrierRoundTrip.FailedChildIds).IsEquivalentTo(barrier.FailedChildIds);
        await Assert.That(barrierRoundTrip.GroupId).IsEqualTo(barrier.GroupId);
        await Assert.That(barrierRoundTrip.IsEarlyUnreachableWake).IsTrue();
        await Assert.That(barrierRoundTrip.JoinPolicy).IsEqualTo(barrier.JoinPolicy);
        await Assert.That(barrierRoundTrip.ParentSessionId).IsEqualTo(barrier.ParentSessionId);
        await Assert.That(barrierRoundTrip.RequiredCount).IsEqualTo(2);
        await Assert.That(barrierRoundTrip.SucceededChildIds).IsEquivalentTo(barrier.SucceededChildIds);
        await Assert.That(barrierRoundTrip.TotalCount).IsEqualTo(3);

        WakeInboxWorkPayload wake = new(42, "sid-w", "msg-9", Urgent: true);
        await Assert.That(WorkItemPayloadSerializer.DeserializeWakeInbox(WorkItemPayloadSerializer.Serialize(wake)))
            .IsEqualTo(wake);

        ResolveInteractionWorkPayload resolve = new(
            "run-1", "sid-r", "gate-1", "approved", "opt-a", "alice", """{"note":"ok"}""", ResetHopCount: true);
        await Assert.That(WorkItemPayloadSerializer.DeserializeResolveInteraction(WorkItemPayloadSerializer.Serialize(resolve)))
            .IsEqualTo(resolve);
    }

    [Test]
    public async Task WorkItemPayloadSerializer_Omits_Nulls_And_Throws_JsonException_On_Null_Json()
    {
        string spawnJson = WorkItemPayloadSerializer.Serialize(new SpawnAgentWorkPayload("r", 1, 0, "coder", "n1"));
        await Assert.That(spawnJson).DoesNotContain("promptTemplate");

        string subSpawnJson = WorkItemPayloadSerializer.Serialize(
            new SubagentSpawnWorkPayload("a", "b", "cr", "cs", "ps"));
        await Assert.That(subSpawnJson).DoesNotContain("artifactRefs");
        await Assert.That(subSpawnJson).DoesNotContain("branch");
        await Assert.That(subSpawnJson).DoesNotContain("groupId");

        await Assert.That(() => WorkItemPayloadSerializer.DeserializeSpawnAgent("null"u8)).Throws<JsonException>();
        await Assert.That(() => WorkItemPayloadSerializer.DeserializeCancelAgent("null"u8)).Throws<JsonException>();
        await Assert.That(() => WorkItemPayloadSerializer.DeserializeEvaluateGate("null"u8)).Throws<JsonException>();
        await Assert.That(() => WorkItemPayloadSerializer.DeserializeParkForHuman("null"u8)).Throws<JsonException>();
        await Assert.That(() => WorkItemPayloadSerializer.DeserializeEscalate("null"u8)).Throws<JsonException>();
        await Assert.That(() => WorkItemPayloadSerializer.DeserializeCompleteRun("null"u8)).Throws<JsonException>();
        await Assert.That(() => WorkItemPayloadSerializer.DeserializeSubagentSpawn("null"u8)).Throws<JsonException>();
        await Assert.That(() => WorkItemPayloadSerializer.DeserializeSubagentFork("null"u8)).Throws<JsonException>();
        await Assert.That(() => WorkItemPayloadSerializer.DeserializeSubagentBarrierWake("null"u8)).Throws<JsonException>();
        await Assert.That(() => WorkItemPayloadSerializer.DeserializeWakeInbox("null"u8)).Throws<JsonException>();
        await Assert.That(() => WorkItemPayloadSerializer.DeserializeResolveInteraction("null"u8)).Throws<JsonException>();
    }

    [Test]
    public async Task AgentWorkItemExecutor_Dispatches_All_Eleven_Types_Legacy_Wire_Aliases_And_Fallback()
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        InMemoryGovernanceLedger ledger = new(clock);
        RunId runId = new("run-exec");
        SessionId sessionId = new("sid-exec");
        await ledger.GetOrCreateAsync(runId, 10m).ConfigureAwait(false);
        _ = await ledger.IncrementHopCountAsync(runId, sessionId).ConfigureAwait(false);

        List<string> seen = [];
        AgentWorkItemExecutor executor = CreateTestExecutor(seen, ledger, clock);

        (string Type, string Json)[] cases = BuildAllDispatchCases(runId.Value, sessionId.Value);

        int idx = 0;
        foreach ((string type, string json) in cases)
        {
            WorkLease lease = CreateLease($"id-{idx++}", runId, type, json, clock);
            WorkResult result = await executor.ExecuteAsync(lease).ConfigureAwait(false);
            await Assert.That(result.Succeeded).IsTrue();
            await Assert.That(result.CompletedAtUtc).IsEqualTo(clock.GetUtcNow());
        }

        await Assert.That(seen).IsEquivalentTo(
        [
            "spawn:coder",
            "cancel:n2",
            "gate:tests",
            "park:review",
            "escalate:n5",
            "complete:ok",
            "subspawn:s1",
            "subspawn:s2",
            "subfork:br1",
            "subfork:br2",
            "barrier:g1",
            "barrier:g2",
            "wake:m1",
            "wake:m2",
            "resolve:approved",
            "fallback:not-json-at-all",
        ]);

        GovernanceRunState? state = await ledger.TryGetAsync(runId).ConfigureAwait(false);
        await Assert.That(state!.HopCountBySession[sessionId.Value]).IsEqualTo(0);
    }

    private static AgentWorkItemExecutor CreateTestExecutor(List<string> seen, IGovernanceLedger ledger, TimeProvider clock) => new(
        new TypedWorkItemHandlers
        {
            OnSpawnAgent = (l, p, _) => RecordAsync(seen, $"spawn:{p.AgentSlug}", l),
            OnCancelAgent = (l, p, _) => RecordAsync(seen, $"cancel:{p.NodeId}", l),
            OnEvaluateGate = (l, p, _) => RecordAsync(seen, $"gate:{p.GateName}", l),
            OnParkForHuman = (l, p, _) => RecordAsync(seen, $"park:{p.Reason}", l),
            OnEscalate = (l, p, _) => RecordAsync(seen, $"escalate:{p.NodeId}", l),
            OnCompleteRun = (l, p, _) => RecordAsync(seen, $"complete:{p.Outcome}", l),
            OnSubagentSpawn = (l, p, _) => RecordAsync(seen, $"subspawn:{p.Agent}", l),
            OnSubagentFork = (l, p, _) => RecordAsync(seen, $"subfork:{p.BranchName}", l),
            OnSubagentBarrierWake = (l, p, _) => RecordAsync(seen, $"barrier:{p.GroupId}", l),
            OnWakeInbox = (l, p, _) => RecordAsync(seen, $"wake:{p.TriggerMessageId}", l),
            OnResolveInteraction = (l, p, _) => RecordAsync(seen, $"resolve:{p.Outcome}", l),
            OnFallback = (l, raw, _) => RecordAsync(seen, $"fallback:{raw}", l),
        },
        governanceLedger: ledger,
        timeProvider: clock);

    private static (string Type, string Json)[] BuildAllDispatchCases(string runId, string sessionId) =>
    [
        (AgentWorkItemExecutor.SpawnAgentPayloadType, WorkItemPayloadSerializer.Serialize(new SpawnAgentWorkPayload(runId, 1, 0, "coder", "n1"))),
        (AgentWorkItemExecutor.CancelAgentPayloadType, WorkItemPayloadSerializer.Serialize(new CancelAgentWorkPayload(runId, 2, 0, "n2", "stop"))),
        (AgentWorkItemExecutor.EvaluateGatePayloadType, WorkItemPayloadSerializer.Serialize(new EvaluateGateWorkPayload(runId, 3, 0, "tests", "n3"))),
        (AgentWorkItemExecutor.ParkForHumanPayloadType, WorkItemPayloadSerializer.Serialize(new ParkForHumanWorkPayload(runId, 4, 0, "review", "sum"))),
        (AgentWorkItemExecutor.EscalatePayloadType, WorkItemPayloadSerializer.Serialize(new EscalateWorkPayload(runId, 5, 0, "err", "n5"))),
        (AgentWorkItemExecutor.CompleteRunPayloadType, WorkItemPayloadSerializer.Serialize(new CompleteRunWorkPayload(runId, 6, 0, "ok", "n6"))),
        (AgentWorkItemExecutor.SubagentSpawnPayloadType, WorkItemPayloadSerializer.Serialize(new SubagentSpawnWorkPayload("s1", "b", "cr", "cs", "ps"))),
        ("spawn_subagent", WorkItemPayloadSerializer.Serialize(new SubagentSpawnWorkPayload("s2", "b", "cr", "cs", "ps"))),
        (AgentWorkItemExecutor.SubagentForkPayloadType, WorkItemPayloadSerializer.Serialize(new SubagentForkWorkPayload("br1", "cs", "ps", "tp"))),
        ("fork_subagent", WorkItemPayloadSerializer.Serialize(new SubagentForkWorkPayload("br2", "cs", "ps", "tp"))),
        (AgentWorkItemExecutor.SubagentBarrierWakePayloadType, WorkItemPayloadSerializer.Serialize(new SubagentBarrierWakeWorkPayload([], "g1", false, "all", "ps", 1, ["c1"], 1))),
        ("barrier_wake", WorkItemPayloadSerializer.Serialize(new SubagentBarrierWakeWorkPayload([], "g2", false, "all", "ps", 1, ["c1"], 1))),
        (AgentWorkItemExecutor.WakeInboxPayloadType, WorkItemPayloadSerializer.Serialize(new WakeInboxWorkPayload(1, "sid", "m1", false))),
        ("inbox_wake", WorkItemPayloadSerializer.Serialize(new WakeInboxWorkPayload(2, "sid", "m2", true))),
        (AgentWorkItemExecutor.ResolveInteractionPayloadType, WorkItemPayloadSerializer.Serialize(new ResolveInteractionWorkPayload(runId, sessionId, "gate-1", "approved", null, null, null, ResetHopCount: true))),
        ("custom.raw", "not-json-at-all"),
    ];

    [Test]
    public async Task AgentWorkItemExecutor_Returns_Failure_On_Invalid_Json_And_Missing_Handler()
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        AgentWorkItemExecutor executor = new(new TypedWorkItemHandlers(), timeProvider: clock);

        WorkResult badJson = await executor
            .ExecuteAsync(CreateLease("bad", new RunId("r"), AgentWorkItemExecutor.SpawnAgentPayloadType, "{broken", clock))
            .ConfigureAwait(false);
        await Assert.That(badJson.Succeeded).IsFalse();
        await Assert.That(badJson.ErrorMessage).Contains("Invalid JSON payload");

        WorkResult missingHandler = await executor
            .ExecuteAsync(CreateLease("miss", new RunId("r"), AgentWorkItemExecutor.SpawnAgentPayloadType, "{}", clock))
            .ConfigureAwait(false);
        await Assert.That(missingHandler.Succeeded).IsFalse();
        await Assert.That(missingHandler.ErrorMessage).Contains("No handler configured");
    }

    [Test]
    public async Task NatsSerializerFactory_RoundTrips_Bare_And_Legacy_Object_Ids()
    {
        IAgentSerializer serializer = NatsSerializerFactory.CreateDefault();
        WorkItem original = new()
        {
            Id = "w1",
            IdempotencyKey = "k1",
            RootRunId = new RunId("run-42"),
            PayloadType = AgentWorkItemExecutor.SpawnAgentPayloadType,
            PayloadJson = "{}",
            PreferredWorkerId = new WorkerId("worker-7"),
            PreferredAccountId = new AccountId("acct-3"),
            RequiredProvider = new AgentProviderId("provider-a"),
            FallbackProviders = [new AgentProviderId("provider-b")],
        };

        ReadOnlyMemory<byte> bytes = serializer.Serialize(original);
        string json = Encoding.UTF8.GetString(bytes.Span);
        await Assert.That(json).Contains("\"rootRunId\":\"run-42\"");
        await Assert.That(json).Contains("\"preferredWorkerId\":\"worker-7\"");
        await Assert.That(json).Contains("\"preferredAccountId\":\"acct-3\"");
        await Assert.That(json).Contains("\"requiredProvider\":\"provider-a\"");

        WorkItem roundTripped = serializer.Deserialize<WorkItem>(bytes.Span);
        await Assert.That(roundTripped.RootRunId).IsEqualTo(original.RootRunId);
        await Assert.That(roundTripped.PreferredWorkerId).IsEqualTo(original.PreferredWorkerId);
        await Assert.That(roundTripped.PreferredAccountId).IsEqualTo(original.PreferredAccountId);
        await Assert.That(roundTripped.RequiredProvider).IsEqualTo(original.RequiredProvider);

        const string legacyJson = """
            {
              "id": "w2",
              "idempotencyKey": "k2",
              "rootRunId": { "value": "run-legacy" },
              "payloadType": "fx.spawn_agent",
              "payloadJson": "{}"
            }
            """;

        byte[] legacyBytes = Encoding.UTF8.GetBytes(legacyJson);
        await Assert.That(() => serializer.Deserialize<WorkItem>(legacyBytes)).Throws<JsonException>();
    }

    [Test]
    public async Task NatsMcpStreamChunkHeaders_ToolSet_Is_Deterministic_And_Handles_Invalid_Inputs()
    {
        HashSet<string> tools = new(StringComparer.Ordinal) { "zeta", "alpha", "middle" };
        string? json = NatsMcpStreamChunkHeaders.SerializeToolSet(tools);
        await Assert.That(json).IsEqualTo("""["alpha","middle","zeta"]""");

        IReadOnlySet<string>? decoded = NatsMcpStreamChunkHeaders.DeserializeToolSet(json);
        await Assert.That(decoded).IsNotNull();
        await Assert.That(decoded!).IsEquivalentTo(["alpha", "middle", "zeta"]);

        await Assert.That(NatsMcpStreamChunkHeaders.SerializeToolSet(null)).IsNull();
        await Assert.That(NatsMcpStreamChunkHeaders.DeserializeToolSet(null)).IsNull();
        await Assert.That(NatsMcpStreamChunkHeaders.DeserializeToolSet("   ")).IsNull();
        await Assert.That(NatsMcpStreamChunkHeaders.DeserializeToolSet("null")).IsNull();
        await Assert.That(NatsMcpStreamChunkHeaders.DeserializeToolSet("{}")).IsNull();
        await Assert.That(NatsMcpStreamChunkHeaders.DeserializeToolSet("\"str\"")).IsNull();
        await Assert.That(NatsMcpStreamChunkHeaders.DeserializeToolSet("[invalid")).IsNull();
        await Assert.That(NatsMcpStreamChunkHeaders.DeserializeToolSet("[1,2]")).IsNull();

        IReadOnlySet<string>? empty = NatsMcpStreamChunkHeaders.DeserializeToolSet("[]");
        await Assert.That(empty).IsNotNull();
        await Assert.That(empty!.Count).IsEqualTo(0);
    }

    [Test]
    public async Task NatsJsonContext_RoundTrips_NatsSessionCreateRequest_Stage2_Fields()
    {
        await Assert.That(NatsJsonContext.Default.Options.Converters.Count).IsEqualTo(0);

        NatsSessionCreateRequest defaults = new();
        await Assert.That(defaults.DisableBackgroundTasks).IsTrue();
        await Assert.That(defaults.DisableBuiltInTools).IsFalse();
        await Assert.That(defaults.MaxCostPerTurnUsd).IsNull();
        await Assert.That(defaults.MaxStepsPerTurn).IsNull();
        await Assert.That(defaults.AdditionalPathDirectories).IsNull();
        await Assert.That(defaults.ExtraEnvironment).IsNull();
        await Assert.That(defaults.ProviderOptionsJson).IsNull();
        await Assert.That(defaults.Metadata).IsNull();

        NatsSessionCreateRequest populated = new()
        {
            SessionId = "sess-nats-s2",
            WorkingDirectory = "/tmp/repo",
            FallbackModel = "claude-haiku-4-5",
            MaxCostPerTurnUsd = 1.25m,
            MaxStepsPerTurn = 12,
            DisableBuiltInTools = true,
            AdditionalPathDirectories = ["/opt/tools/bin", "/usr/local/bin"],
            ExtraEnvironment = new Dictionary<string, string>(StringComparer.Ordinal) { ["FOO"] = "bar" },
            DisableBackgroundTasks = false,
            ProviderOptionsJson = new Dictionary<AgentProviderId, string>
            {
                [AgentProviderId.Claude] = """{"setting":true}""",
            },
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["tenant"] = "acme" },
        };

        string reqJson = JsonSerializer.Serialize(populated, NatsJsonContext.Default.NatsSessionCreateRequest);
        NatsSessionCreateRequest reqRt = JsonSerializer.Deserialize(reqJson, NatsJsonContext.Default.NatsSessionCreateRequest)!;
        await Assert.That(reqRt.FallbackModel).IsEqualTo(populated.FallbackModel);
        await Assert.That(reqRt.MaxCostPerTurnUsd).IsEqualTo(1.25m);
        await Assert.That(reqRt.MaxStepsPerTurn).IsEqualTo(12);
        await Assert.That(reqRt.DisableBuiltInTools).IsTrue();
        await Assert.That(reqRt.AdditionalPathDirectories!).IsEquivalentTo(populated.AdditionalPathDirectories!);
        await Assert.That(reqRt.ExtraEnvironment!["FOO"]).IsEqualTo("bar");
        await Assert.That(reqRt.DisableBackgroundTasks).IsFalse();
        await Assert.That(reqRt.ProviderOptionsJson![AgentProviderId.Claude]).IsEqualTo("""{"setting":true}""");
        await Assert.That(reqRt.Metadata!["tenant"]).IsEqualTo("acme");
    }

    [Test]
    public async Task NatsJsonContext_RoundTrips_TurnResult_Stage2_Fields()
    {
        TurnDiagnostics diagnostics = new()
        {
            HttpStatusCode = 400,
            ErrorCode = "content_policy",
            ErrorType = "policy_error",
            ErrorOrigin = "upstream",
            Summary = "Policy refusal",
            ProviderMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["raw_subtype"] = "error_refusal",
                ["terminal_reason"] = "safety",
                ["safety_stops"] = "1",
            },
        };

        string diagJson = JsonSerializer.Serialize(diagnostics, NatsJsonContext.Default.TurnDiagnostics);
        TurnDiagnostics diagRt = JsonSerializer.Deserialize(diagJson, NatsJsonContext.Default.TurnDiagnostics)!;
        await Assert.That(diagRt.HttpStatusCode).IsEqualTo(400);
        await Assert.That(diagRt.ErrorCode).IsEqualTo("content_policy");
        await Assert.That(diagRt.ProviderMetadata!["safety_stops"]).IsEqualTo("1");

        TurnResult result = new()
        {
            SessionId = new SessionId("sess-nats-s2"),
            TurnId = "turn-s2",
            SendKey = "send-s2",
            Outcome = TurnOutcome.Refusal,
            ResponseText = "refused",
            StopReason = "refusal",
            Errors = ["err-1", "err-2"],
            NumTurns = 3,
            DurationApiMs = 450,
            Model = "claude-sonnet-4-6",
            Diagnostics = diagnostics,
        };

        string resJson = JsonSerializer.Serialize(result, NatsJsonContext.Default.TurnResult);
        TurnResult resRt = JsonSerializer.Deserialize(resJson, NatsJsonContext.Default.TurnResult)!;
        await Assert.That(resRt.Outcome).IsEqualTo(TurnOutcome.Refusal);
        await Assert.That(resRt.StopReason).IsEqualTo("refusal");
        await Assert.That(resRt.Errors).IsEquivalentTo(result.Errors);
        await Assert.That(resRt.NumTurns).IsEqualTo(3);
        await Assert.That(resRt.DurationApiMs).IsEqualTo(450L);
        await Assert.That(resRt.Model).IsEqualTo("claude-sonnet-4-6");
        await Assert.That(resRt.Diagnostics).IsNotNull();
        await Assert.That(resRt.Diagnostics!.ErrorType).IsEqualTo("policy_error");
        await Assert.That(resRt.Diagnostics.ErrorOrigin).IsEqualTo("upstream");
        await Assert.That(resRt.Diagnostics.Summary).IsEqualTo("Policy refusal");
        await Assert.That(resRt.Diagnostics.ProviderMetadata!["terminal_reason"]).IsEqualTo("safety");
    }

    [Test]
    public async Task JsonRpcConnection_Uses_Static_Empty_Object_For_Missing_Params()
    {
        JsonElement? capturedParams = null;
        using JsonRpcConnection connection = new(
            new NullLineWriter(),
            notificationHandler: (_, parameters, _) =>
            {
                capturedParams = parameters;
                return ValueTask.CompletedTask;
            });

        ReadOnlyMemory<byte> frame = """{"jsonrpc":"2.0","method":"ping"}"""u8.ToArray();
        await connection.ProcessInboundLineAsync(frame).ConfigureAwait(false);

        await Assert.That(capturedParams.HasValue).IsTrue();
        await Assert.That(capturedParams!.Value.ValueKind).IsEqualTo(JsonValueKind.Object);
        await Assert.That(capturedParams.Value.EnumerateObject().Count()).IsEqualTo(0);
    }

    [Test]
    public async Task CancelAgentWorkPayload_StrictHost_And_StepOwnershipRecord_RoundTrip_And_Forward_To_Executor()
    {
        await Assert.That(NatsJsonContext.Default.Options.Converters.Count).IsEqualTo(0);

        CancelAgentWorkPayload fiveArg = new("run-c", 2, 0, "n-c", "stop");
        string fiveArgJson = WorkItemPayloadSerializer.Serialize(fiveArg);
        await Assert.That(fiveArgJson).DoesNotContain("sessionId");
        await Assert.That(fiveArgJson).DoesNotContain("ownerWorkerId");

        const string legacyJson = """{"runId":"run-leg","sequence":1,"effectIndex":0,"nodeId":"n-leg","reason":"old"}""";
        CancelAgentWorkPayload legacyRt = WorkItemPayloadSerializer.DeserializeCancelAgent(legacyJson);
        await Assert.That(legacyRt.SessionId).IsNull();
        await Assert.That(legacyRt.OwnerWorkerId).IsNull();

        CancelAgentWorkPayload sevenArg = new("run-c", 2, 0, "n-c", "stop", "sid-c", "w-c");
        CancelAgentWorkPayload sevenArgRt = WorkItemPayloadSerializer.DeserializeCancelAgent(WorkItemPayloadSerializer.Serialize(sevenArg));
        await Assert.That(sevenArgRt).IsEqualTo(sevenArg);

        string modeJson = JsonSerializer.Serialize(RoutingMode.StrictHost, NatsJsonContext.Default.RoutingMode);
        await Assert.That(JsonSerializer.Deserialize(modeJson, NatsJsonContext.Default.RoutingMode)).IsEqualTo(RoutingMode.StrictHost);

        NatsRunStepOwnershipRecord ownership = new()
        {
            RunId = "run-own",
            NodeId = "node-1",
            SessionId = "sid-1",
            OwnerWorkerId = "worker-1",
            WorkerEpoch = 7UL,
            UpdatedAtUtc = new DateTimeOffset(2026, 12, 29, 4, 0, 0, TimeSpan.Zero),
        };
        string ownJson = JsonSerializer.Serialize(ownership, NatsJsonContext.Default.NatsRunStepOwnershipRecord);
        NatsRunStepOwnershipRecord ownRt = JsonSerializer.Deserialize(ownJson, NatsJsonContext.Default.NatsRunStepOwnershipRecord)!;
        await Assert.That(ownRt).IsEqualTo(ownership);

        CancelAgentWorkPayload? received = null;
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 29, 4, 0, 0, TimeSpan.Zero));
        AgentWorkItemExecutor executor = new(
            new TypedWorkItemHandlers
            {
                OnCancelAgent = (lease, payload, _) =>
                {
                    received = payload;
                    return Task.FromResult(new WorkResult(lease.Item.Id, lease.Item.IdempotencyKey, Succeeded: true));
                },
            },
            timeProvider: clock);

        WorkResult execResult = await executor
            .ExecuteAsync(CreateLease("cancel-fwd", new RunId("run-c"), AgentWorkItemExecutor.CancelAgentPayloadType, WorkItemPayloadSerializer.Serialize(sevenArg), clock))
            .ConfigureAwait(false);
        await Assert.That(execResult.Succeeded).IsTrue();
        await Assert.That(received).IsNotNull();
        await Assert.That(received!.SessionId).IsEqualTo("sid-c");
        await Assert.That(received.OwnerWorkerId).IsEqualTo("w-c");
    }

    private static Task<WorkResult> RecordAsync(List<string> seen, string label, WorkLease lease)
    {
        seen.Add(label);
        return Task.FromResult(new WorkResult(lease.Item.Id, lease.Item.IdempotencyKey, Succeeded: true));
    }

    private static WorkLease CreateLease(string id, RunId runId, string payloadType, string payloadJson, TimeProvider clock)
    {
        DateTimeOffset now = clock.GetUtcNow();
        WorkItem item = new()
        {
            Id = id,
            IdempotencyKey = id,
            RootRunId = runId,
            Lane = WorkPriorityLane.P1InFlightAndWarmForks,
            PayloadType = payloadType,
            PayloadJson = payloadJson,
        };
        return new WorkLease(
            LeaseId: $"lease-{id}",
            Item: item,
            WorkerId: new WorkerId("worker-test"),
            AssignedProvider: null,
            AssignedAccountId: null,
            DeliveryAttempt: 1,
            LeasedAtUtc: now,
            ExpiresAtUtc: now.AddMinutes(1));
    }

    private sealed class NullLineWriter : ILineWriter
    {
        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }
}
