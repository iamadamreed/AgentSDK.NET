using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.BehaviorTree.Tests;

public sealed class BehaviorTreeEngineTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task RootFirst_Reflexes_Handle_Park_Resume_Abort_Escalate_And_Clock()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "reflex-flow",
            Bt.Select(
                id: "root",
                children:
                [
                    Bt.When("RESUME", FlowDirective.Resume, byOwner: true),
                    Bt.When("PARK", FlowDirective.Park, reason: "operator pause"),
                    Bt.When("ABORT", FlowDirective.Abort, reason: "stop"),
                    Bt.When("ESCALATE", FlowDirective.Escalate, reason: "help"),
                    Bt.Agent("coder", id: "coder", doneCue: "work.ok", failCue: "work.fail"),
                ]));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, IReadOnlyList<BehaviorEffect> entryFx) = engine.Start(def, initialBudgetUsd: 5.0m);
        await Assert.That(entryFx.OfType<SpawnAgentEffect>().Count()).IsEqualTo(1);
        await Assert.That(state.ActiveLeaves.Any(static l => string.Equals(l.LeafId, "coder", StringComparison.Ordinal))).IsTrue();

        BehaviorStepResult<BehaviorState> tick = engine.Step(def, state, new BehaviorInput("CLOCK", AtUtc: BaseTime));
        await Assert.That(tick.WasRejected).IsFalse();
        await Assert.That(tick.NextState.IsParked).IsFalse();

        BehaviorStepResult<BehaviorState> parked = engine.Step(def, tick.NextState, new BehaviorInput("PARK"));
        await Assert.That(parked.WasRejected).IsFalse();
        await Assert.That(parked.NextState.IsParked).IsTrue();
        await Assert.That(parked.Effects.OfType<ParkForHumanEffect>().Count()).IsEqualTo(1);

        BehaviorStepResult<BehaviorState> deniedResume = engine.Step(
            def,
            parked.NextState,
            new BehaviorInput("RESUME", By: "guest", IsOwner: false));
        await Assert.That(deniedResume.WasRejected).IsTrue();

        BehaviorStepResult<BehaviorState> resumed = engine.Step(
            def,
            parked.NextState,
            new BehaviorInput("RESUME", By: "owner", IsOwner: true));
        await Assert.That(resumed.WasRejected).IsFalse();
        await Assert.That(resumed.NextState.IsParked).IsFalse();
        await Assert.That(resumed.NextState.ActiveLeaves.Any(static l => string.Equals(l.LeafId, "coder", StringComparison.Ordinal))).IsTrue();

        BehaviorStepResult<BehaviorState> aborted = engine.Step(def, parked.NextState, new BehaviorInput("ABORT"));
        await Assert.That(aborted.WasRejected).IsFalse();
        await Assert.That(aborted.NextState.IsCompleted).IsTrue();
        await Assert.That(aborted.Effects.OfType<CompleteRunEffect>().Count()).IsEqualTo(1);

        BehaviorStepResult<BehaviorState> escalated = engine.Step(def, parked.NextState, new BehaviorInput("ESCALATE"));
        await Assert.That(escalated.WasRejected).IsFalse();
        await Assert.That(escalated.NextState.IsCompleted).IsTrue();
        await Assert.That(escalated.Effects.OfType<EscalateEffect>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Sequence_Advances_In_Order_And_Routes_Failure_To_OnFail()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "seq-flow",
            Bt.Sequence(
                id: "pipeline",
                onFail: "recover",
                children:
                [
                    Bt.Agent("planner", id: "plan", producesArtifacts: ["PLAN.md"], doneCue: "plan.ok", failCue: "plan.fail"),
                    Bt.Agent("coder", id: "code", doneCue: "code.ok", failCue: "code.fail"),
                    Bt.Gate("verify", id: "verify", passCue: "verify.pass", failCue: "verify.fail"),
                ]),
            ("recover", Bt.Directive(FlowDirective.Escalate, reason: "pipeline failed")));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, IReadOnlyList<BehaviorEffect> fx) = engine.Start(def);
        await Assert.That(fx.OfType<SpawnAgentEffect>().Single().AgentSlug).IsEqualTo("planner");

        BehaviorStepResult<BehaviorState> afterPlan = engine.Step(def, state, new BehaviorInput("plan.ok"));
        await Assert.That(afterPlan.WasRejected).IsFalse();
        await Assert.That(afterPlan.NextState.PresentArtifacts).Contains("PLAN.md");
        await Assert.That(afterPlan.Effects.OfType<SpawnAgentEffect>().Single().AgentSlug).IsEqualTo("coder");

        BehaviorStepResult<BehaviorState> failed = engine.Step(def, afterPlan.NextState, new BehaviorInput("code.fail"));
        await Assert.That(failed.WasRejected).IsFalse();
        await Assert.That(failed.NextState.IsCompleted).IsTrue();
        await Assert.That(failed.Effects.OfType<EscalateEffect>().Count()).IsEqualTo(1);

        BehaviorStepResult<BehaviorState> afterCode = engine.Step(def, afterPlan.NextState, new BehaviorInput("code.ok"));
        await Assert.That(afterCode.Effects.OfType<EvaluateGateEffect>().Single().GateName).IsEqualTo("verify");

        BehaviorStepResult<BehaviorState> done = engine.Step(def, afterCode.NextState, new BehaviorInput("verify.pass"));
        await Assert.That(done.NextState.IsCompleted).IsTrue();
        await Assert.That(done.NextState.PassedGates).Contains("verify");
    }

    [Test]
    public async Task ThreeTier_Fallback_Tries_Tiers_In_Order_And_Uses_Otherwise_When_All_Fail()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "fallback-3tier",
            Bt.Fallback(
                id: "tiers",
                otherwise: FlowDirective.Escalate,
                children:
                [
                    Bt.Agent("tier1", id: "t1", doneCue: "t1.ok", failCue: "t1.fail"),
                    Bt.Agent("tier2", id: "t2", doneCue: "t2.ok", failCue: "t2.fail"),
                    Bt.Agent("tier3", id: "t3", doneCue: "t3.ok", failCue: "t3.fail"),
                ]));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, _) = engine.Start(def);

        BehaviorStepResult<BehaviorState> s1 = engine.Step(def, state, new BehaviorInput("t1.fail"));
        await Assert.That(s1.Effects.OfType<SpawnAgentEffect>().Single().AgentSlug).IsEqualTo("tier2");

        BehaviorStepResult<BehaviorState> s2 = engine.Step(def, s1.NextState, new BehaviorInput("t2.fail"));
        await Assert.That(s2.Effects.OfType<SpawnAgentEffect>().Single().AgentSlug).IsEqualTo("tier3");

        BehaviorStepResult<BehaviorState> win = engine.Step(def, s2.NextState, new BehaviorInput("t3.ok"));
        await Assert.That(win.NextState.IsCompleted).IsTrue();
        await Assert.That(win.Effects.OfType<CompleteRunEffect>().Count()).IsEqualTo(1);

        BehaviorStepResult<BehaviorState> allFailed = engine.Step(def, s2.NextState, new BehaviorInput("t3.fail"));
        await Assert.That(allFailed.NextState.IsCompleted).IsTrue();
        await Assert.That(allFailed.Effects.OfType<EscalateEffect>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Parallel_All_Waits_For_All_Branches_And_Cancels_On_First_Failure()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "par-all",
            Bt.Parallel(
                join: ParallelJoinMode.All,
                id: "review",
                onFail: FlowDirective.Escalate,
                children:
                [
                    Bt.Agent("reviewer", id: "r1", doneCue: "r1.ok", failCue: "r1.fail"),
                    Bt.Agent("security", id: "r2", doneCue: "r2.ok", failCue: "r2.fail"),
                ]));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, IReadOnlyList<BehaviorEffect> startFx) = engine.Start(def);
        await Assert.That(startFx.OfType<SpawnAgentEffect>().Count()).IsEqualTo(2);

        BehaviorStepResult<BehaviorState> oneOk = engine.Step(def, state, new BehaviorInput("r1.ok"));
        await Assert.That(oneOk.NextState.IsCompleted).IsFalse();
        await Assert.That(oneOk.NextState.ActiveLeaves.Count).IsEqualTo(1);

        BehaviorStepResult<BehaviorState> bothOk = engine.Step(def, oneOk.NextState, new BehaviorInput("r2.ok"));
        await Assert.That(bothOk.NextState.IsCompleted).IsTrue();

        BehaviorStepResult<BehaviorState> failFast = engine.Step(def, state, new BehaviorInput("r1.fail"));
        await Assert.That(failFast.NextState.IsCompleted).IsTrue();
        await Assert.That(failFast.Effects.OfType<CancelAgentEffect>().Single().NodeId).IsEqualTo("r2");
        await Assert.That(failFast.Effects.OfType<EscalateEffect>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Parallel_Any_And_Quorum2_Emit_CancelAgentEffect_On_ShortCircuit()
    {
        BehaviorTreeDefinition anyDef = Bt.Tree(
            "par-any",
            Bt.Parallel(
                join: ParallelJoinMode.Any,
                id: "race",
                children:
                [
                    Bt.Agent("a", id: "a", doneCue: "a.ok", failCue: "a.fail"),
                    Bt.Agent("b", id: "b", doneCue: "b.ok", failCue: "b.fail"),
                ]));

        BehaviorTreeEngine engine = new();
        (BehaviorState anyStart, _) = engine.Start(anyDef);
        BehaviorStepResult<BehaviorState> anyWin = engine.Step(anyDef, anyStart, new BehaviorInput("a.ok"));
        await Assert.That(anyWin.NextState.IsCompleted).IsTrue();
        await Assert.That(anyWin.Effects.OfType<CancelAgentEffect>().Single().NodeId).IsEqualTo("b");

        BehaviorTreeDefinition quorumDef = Bt.Tree(
            "par-quorum",
            Bt.Parallel(
                join: ParallelJoinMode.Quorum,
                quorum: 2,
                id: "vote",
                children:
                [
                    Bt.Agent("v1", id: "v1", doneCue: "v1.ok", failCue: "v1.fail"),
                    Bt.Agent("v2", id: "v2", doneCue: "v2.ok", failCue: "v2.fail"),
                    Bt.Agent("v3", id: "v3", doneCue: "v3.ok", failCue: "v3.fail"),
                ]));

        (BehaviorState qStart, _) = engine.Start(quorumDef);
        BehaviorStepResult<BehaviorState> q1 = engine.Step(quorumDef, qStart, new BehaviorInput("v1.ok"));
        await Assert.That(q1.NextState.IsCompleted).IsFalse();
        await Assert.That(q1.Effects.OfType<CancelAgentEffect>().Count()).IsEqualTo(0);

        BehaviorStepResult<BehaviorState> q2 = engine.Step(quorumDef, q1.NextState, new BehaviorInput("v2.ok"));
        await Assert.That(q2.NextState.IsCompleted).IsTrue();
        await Assert.That(q2.Effects.OfType<CancelAgentEffect>().Single().NodeId).IsEqualTo("v3");
    }

    [Test]
    public async Task Await_Branches_Enforce_ByOwner_And_Otherwise()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "await-flow",
            Bt.Await(
                gateName: "approval_gate",
                reason: "needs sign-off",
                id: "wait",
                otherwise: FlowDirective.Escalate,
                branches:
                [
                    Bt.When("approve", FlowDirective.Complete, byOwner: true),
                    Bt.When("reject", FlowDirective.Abort),
                ]));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, IReadOnlyList<BehaviorEffect> startFx) = engine.Start(def);
        await Assert.That(startFx.OfType<EvaluateGateEffect>().Single().GateName).IsEqualTo("approval_gate");

        BehaviorStepResult<BehaviorState> nonOwner = engine.Step(
            def,
            state,
            new BehaviorInput("approve", By: "bot", IsOwner: false));
        await Assert.That(nonOwner.WasRejected).IsTrue();

        BehaviorStepResult<BehaviorState> ownerApprove = engine.Step(
            def,
            state,
            new BehaviorInput("approve", By: "lead", IsOwner: true));
        await Assert.That(ownerApprove.WasRejected).IsFalse();
        await Assert.That(ownerApprove.NextState.IsCompleted).IsTrue();

        BehaviorStepResult<BehaviorState> rejected = engine.Step(def, state, new BehaviorInput("reject"));
        await Assert.That(rejected.NextState.IsCompleted).IsTrue();
    }

    [Test]
    public async Task Use_Shared_Subtree_Records_Caller_Provenance_In_FiredAddresses()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "use-flow",
            Bt.Sequence(
                id: "main",
                children:
                [
                    Bt.Use("shared_check", id: "first_call"),
                    Bt.Use("shared_check", id: "second_call"),
                ]),
            ("shared_check", Bt.Gate("lint", id: "lint_gate", passCue: "lint.pass", failCue: "lint.fail")));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, _) = engine.Start(def);
        BehaviorStepResult<BehaviorState> step1 = engine.Step(def, state, new BehaviorInput("lint.pass"));
        await Assert.That(step1.WasRejected).IsFalse();
        await Assert.That(step1.FiredAddresses.Any(static a => a.Contains('@', StringComparison.Ordinal))).IsTrue();
        await Assert.That(step1.NextState.IsCompleted).IsFalse();

        BehaviorStepResult<BehaviorState> step2 = engine.Step(def, step1.NextState, new BehaviorInput("lint.pass"));
        await Assert.That(step2.NextState.IsCompleted).IsTrue();
    }

    [Test]
    public async Task Counts_Node_Vs_Run_Scope_And_Exhausted_Routing()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "counts-flow",
            Bt.Sequence(
                id: "outer",
                counts: Bt.Counts(("global_fail", Bt.Count(2, CountScope.Run, FlowDirective.Abort))),
                children:
                [
                    Bt.Await(
                        reason: "looping step",
                        id: "step_a",
                        counts: Bt.Counts(("local_retry", Bt.Count(2, CountScope.Node, FlowDirective.Escalate))),
                        branches:
                        [
                            Bt.When("retry_local", FlowDirective.Retry, spends: ["local_retry"]),
                            Bt.When("fail_global", FlowDirective.Retry, spends: ["global_fail"]),
                            Bt.When("done", FlowDirective.Succeed),
                        ]),
                ]));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, _) = engine.Start(def);

        BehaviorStepResult<BehaviorState> r1 = engine.Step(def, state, new BehaviorInput("retry_local"));
        await Assert.That(r1.NextState.IsCompleted).IsFalse();

        BehaviorStepResult<BehaviorState> r2 = engine.Step(def, r1.NextState, new BehaviorInput("retry_local"));
        await Assert.That(r2.NextState.IsCompleted).IsFalse();

        BehaviorStepResult<BehaviorState> r3 = engine.Step(def, r2.NextState, new BehaviorInput("retry_local"));
        await Assert.That(r3.NextState.IsCompleted).IsTrue();
        await Assert.That(r3.Effects.OfType<EscalateEffect>().Count()).IsEqualTo(1);

        BehaviorStepResult<BehaviorState> g1 = engine.Step(def, state, new BehaviorInput("fail_global"));
        BehaviorStepResult<BehaviorState> g2 = engine.Step(def, g1.NextState, new BehaviorInput("fail_global"));
        await Assert.That(g2.NextState.IsCompleted).IsFalse();
        BehaviorStepResult<BehaviorState> g3 = engine.Step(def, g2.NextState, new BehaviorInput("fail_global"));
        await Assert.That(g3.NextState.IsCompleted).IsTrue();
        await Assert.That(g3.Effects.OfType<CompleteRunEffect>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Once_Latches_And_Bounded_Cel_Guard_And_StepBudget_Cutoff()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "guard-once-flow",
            Bt.Await(
                reason: "decision",
                id: "dec",
                branches:
                [
                    Bt.When(
                        "boost",
                        FlowDirective.Retry,
                        once: OnceScope.Run,
                        guard: "event.confidence >= 0.8"),
                    Bt.When("finish", FlowDirective.Complete),
                ]));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, _) = engine.Start(def, initialBudgetUsd: 10.0m);

        BehaviorStepResult<BehaviorState> lowConf = engine.Step(
            def,
            state,
            new BehaviorInput("boost", Confidence: 0.4));
        await Assert.That(lowConf.WasRejected).IsTrue();

        BehaviorStepResult<BehaviorState> firstBoost = engine.Step(
            def,
            state,
            new BehaviorInput("boost", Confidence: 0.9));
        await Assert.That(firstBoost.WasRejected).IsFalse();

        BehaviorStepResult<BehaviorState> secondBoost = engine.Step(
            def,
            firstBoost.NextState,
            new BehaviorInput("boost", Confidence: 0.95));
        await Assert.That(secondBoost.WasRejected).IsTrue();

        BehaviorTreeDefinition tinyLimitDef = def with
        {
            Limits = new BehaviorLimits { MaxStepsPerTick = 0 },
        };
        BehaviorStepResult<BehaviorState> cutOff = engine.Step(
            tinyLimitDef,
            state,
            new BehaviorInput("finish"));
        await Assert.That(cutOff.WasRejected).IsTrue();
    }

    [Test]
    public async Task MutatesWorkspace_Automatically_Clears_Previously_Passed_Gates()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "taint-flow",
            Bt.Sequence(
                id: "seq",
                children:
                [
                    Bt.Gate("verify", id: "v1", passCue: "v1.pass", failCue: "v1.fail"),
                    Bt.Agent("reviewer", id: "inspect", mutatesWorkspace: false, doneCue: "inspect.ok", failCue: "inspect.fail"),
                    Bt.Agent("coder", id: "edit", mutatesWorkspace: true, doneCue: "edit.ok", failCue: "edit.fail"),
                    Bt.Gate("verify", id: "v2", passCue: "v2.pass", failCue: "v2.fail"),
                ]));

        BehaviorTreeEngine engine = new();
        (BehaviorState state, _) = engine.Start(def);

        BehaviorStepResult<BehaviorState> afterV1 = engine.Step(def, state, new BehaviorInput("v1.pass"));
        await Assert.That(afterV1.NextState.PassedGates).Contains("verify");

        BehaviorStepResult<BehaviorState> onEnterEdit = engine.Step(def, afterV1.NextState, new BehaviorInput("inspect.ok"));
        await Assert.That(onEnterEdit.NextState.PassedGates).DoesNotContain("verify");

        BehaviorStepResult<BehaviorState> afterEdit = engine.Step(def, onEnterEdit.NextState, new BehaviorInput("edit.ok"));
        await Assert.That(afterEdit.NextState.PassedGates).DoesNotContain("verify");

        BehaviorStepResult<BehaviorState> afterV2 = engine.Step(def, afterEdit.NextState, new BehaviorInput("v2.pass"));
        await Assert.That(afterV2.NextState.PassedGates).Contains("verify");
    }

    [Test]
    public async Task Json_RoundTrip_Rejects_Unknown_Properties_And_Exports_Schema()
    {
        BehaviorTreeDefinition flow = SoftwareFactoryFlows.CreateIssueToPrFlow();
        string json = BehaviorJsonSerializer.Serialize(flow);
        BehaviorTreeDefinition roundTripped = BehaviorJsonSerializer.DeserializeDefinition(json);

        await Assert.That(roundTripped.Id).IsEqualTo(flow.Id);
        await Assert.That(roundTripped.Version).IsEqualTo(flow.Version);
        await Assert.That(roundTripped.ComputeHash()).IsEqualTo(flow.ComputeHash());

        BehaviorTreeEngine engine = new();
        (BehaviorState start, _) = engine.Start(roundTripped, initialBudgetUsd: 10.0m);
        BehaviorState rtState = BehaviorJsonSerializer.DeserializeState(BehaviorJsonSerializer.SerializeState(start));
        await Assert.That(rtState.FlowHash).IsEqualTo(start.FlowHash);
        await Assert.That(rtState.RemainingBudgetUsd).IsEqualTo(10.0m);

        BehaviorInput input = new("PARK", By: "op", IsOwner: true, AtUtc: BaseTime);
        BehaviorInput rtInput = BehaviorJsonSerializer.DeserializeInput(BehaviorJsonSerializer.SerializeInput(input));
        await Assert.That(rtInput.Cue).IsEqualTo("PARK");
        await Assert.That(rtInput.IsOwner).IsTrue();

        string badJson = json.TrimEnd()[..^1] + ",\"unknownExtraField\":123}";
        await Assert.That(() => BehaviorJsonSerializer.DeserializeDefinition(badJson))
            .Throws<JsonException>();

        string schema = BehaviorJsonSerializer.ExportDefinitionJsonSchema();
        using JsonDocument doc = JsonDocument.Parse(schema);
        await Assert.That(doc.RootElement.ValueKind).IsEqualTo(JsonValueKind.Object);
        await Assert.That(schema).Contains("properties", StringComparison.Ordinal);
    }

    [Test]
    public async Task Placement_Propagates_On_Effects_RoundTrips_Json_And_Updates_Hash()
    {
        NodePlacementSpec agentPlacement = new()
        {
            TargetWorkerId = new WorkerId("worker-gpu-1"),
            StrictTarget = true,
            PlacementTags = ["gpu", "linux"],
            RequiredHostCapabilities = ["cuda"],
        };
        NodePlacementSpec gatePlacement = new() { PlacementTags = ["ci"], RequiredHostCapabilities = ["dotnet-10"] };

        BehaviorTreeDefinition withoutPlacement = BuildPlacementTestFlow(null, null);
        BehaviorTreeDefinition withPlacement = BuildPlacementTestFlow(agentPlacement, gatePlacement);

        await Assert.That(BehaviorTreeJsonContext.Default.Options.Converters.Count).IsEqualTo(0);
        await Assert.That(BehaviorJsonSerializer.Serialize(withoutPlacement)).DoesNotContain("\"placement\"", StringComparison.Ordinal);

        string json = BehaviorJsonSerializer.Serialize(withPlacement);
        BehaviorTreeDefinition roundTripped = BehaviorJsonSerializer.DeserializeDefinition(json);
        await Assert.That(roundTripped.ComputeHash()).IsEqualTo(withPlacement.ComputeHash());
        await Assert.That(roundTripped.ComputeHash()).IsNotEqualTo(withoutPlacement.ComputeHash());

        BehaviorTreeEngine engine = new();
        (BehaviorState startState, IReadOnlyList<BehaviorEffect> startEffects) = engine.Start(roundTripped);
        SpawnAgentEffect spawnFx = startEffects.OfType<SpawnAgentEffect>().Single();
        await Assert.That(spawnFx.Placement!.TargetWorkerId).IsEqualTo(new WorkerId("worker-gpu-1"));
        await Assert.That(spawnFx.Placement.StrictTarget).IsTrue();
        await Assert.That(spawnFx.Placement.PlacementTags).IsEquivalentTo(["gpu", "linux"]);
        await Assert.That(spawnFx.Placement.RequiredHostCapabilities).IsEquivalentTo(["cuda"]);

        BehaviorStepResult<BehaviorState> afterCode = engine.Step(roundTripped, startState, new BehaviorInput("work.ok"));
        EvaluateGateEffect gateFx = afterCode.Effects.OfType<EvaluateGateEffect>().Single();
        await Assert.That(gateFx.Placement!.TargetWorkerId).IsNull();
        await Assert.That(gateFx.Placement.StrictTarget).IsFalse();
        await Assert.That(gateFx.Placement.PlacementTags).IsEquivalentTo(["ci"]);
        await Assert.That(gateFx.Placement.RequiredHostCapabilities).IsEquivalentTo(["dotnet-10"]);

        string badJson = json.Replace("\"strictTarget\":true", "\"strictTarget\":true,\"unknownPlacementField\":1", StringComparison.Ordinal);
        await Assert.That(() => BehaviorJsonSerializer.DeserializeDefinition(badJson)).Throws<JsonException>();
    }

    private static BehaviorTreeDefinition BuildPlacementTestFlow(
        NodePlacementSpec? agentPlacement,
        NodePlacementSpec? gatePlacement) => Bt.Tree(
            "placement-flow",
            Bt.Sequence(
                id: "root",
                children:
                [
                    Bt.Agent("coder", id: "code", doneCue: "work.ok", failCue: "work.fail", placement: agentPlacement),
                    Bt.Gate("verify", id: "verify", passCue: "verify.pass", failCue: "verify.fail", placement: gatePlacement),
                ]));
}
