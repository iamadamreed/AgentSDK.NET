using System.Diagnostics;
using AgentSdk.Abstractions.Identifiers;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.BehaviorTree.Tests;

public sealed class BehaviorTreeValidatorTests
{
    [Test]
    public async Task IssueToPrFlow_And_AdaptiveTieredFlow_Pass_Validation()
    {
        BehaviorTreeDefinition standard = SoftwareFactoryFlows.CreateIssueToPrFlow();
        BehaviorValidationReport standardReport = BehaviorTreeValidator.Validate(standard);
        await Assert.That(standardReport.IsValid).IsTrue();
        await Assert.That(standardReport.Problems.Count).IsEqualTo(0);

        BehaviorTreeDefinition adaptive = SoftwareFactoryFlows.CreateAdaptiveTieredIssueToPrFlow();
        BehaviorValidationReport adaptiveReport = BehaviorTreeValidator.Validate(adaptive);
        await Assert.That(adaptiveReport.IsValid).IsTrue();
        await Assert.That(adaptiveReport.Problems.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Validator_Reports_AGBT001_Through_AGBT006_And_AGBT009_AGBT010()
    {
        // AGBT001: empty id
        BehaviorTreeDefinition badShape = Bt.Tree(string.Empty, Bt.Agent("coder"));
        await AssertHasCodeAsync(badShape, "AGBT001").ConfigureAwait(false);

        // AGBT002: dangling reference
        BehaviorTreeDefinition dangling = Bt.Tree("dangling", Bt.Sequence(BehaviorChild.FromRef("missing_node")));
        await AssertHasCodeAsync(dangling, "AGBT002").ConfigureAwait(false);

        // AGBT003: synchronous non-parking cycle
        BehaviorTreeDefinition syncCycle = Bt.Tree(
            "sync-cycle",
            Bt.Use("a"),
            ("a", Bt.Use("b")),
            ("b", Bt.Use("a")));
        await AssertHasCodeAsync(syncCycle, "AGBT003").ConfigureAwait(false);

        // AGBT004: unbounded retry loop
        BehaviorTreeDefinition unbounded = Bt.Tree(
            "unbounded-retry",
            Bt.Await(reason: "loop", id: "loop", branches: [Bt.When("again", FlowDirective.Retry)]));
        await AssertHasCodeAsync(unbounded, "AGBT004").ConfigureAwait(false);

        // AGBT005: undeclared count reference
        BehaviorTreeDefinition badCount = Bt.Tree(
            "bad-count",
            Bt.Await(reason: "wait", id: "w", branches: [Bt.When("go", FlowDirective.Retry, spends: ["ghost_count"])]));
        await AssertHasCodeAsync(badCount, "AGBT005").ConfigureAwait(false);

        // AGBT006: malformed leaf
        BehaviorTreeDefinition emptyAwait = Bt.Tree("empty-await", Bt.Await(reason: "nothing", id: "a"));
        await AssertHasCodeAsync(emptyAwait, "AGBT006").ConfigureAwait(false);

        // AGBT009: invalid guard expression syntax / identifier
        BehaviorTreeDefinition badGuard = Bt.Tree(
            "bad-guard",
            Bt.Await(reason: "wait", id: "w", branches: [Bt.When("go", FlowDirective.Complete, guard: "unknown.ident == 1")]));
        await AssertHasCodeAsync(badGuard, "AGBT009").ConfigureAwait(false);

        // AGBT010: step bound exceeded
        BehaviorTreeDefinition tinyBudget = Bt.Tree(
            "tiny-budget",
            Bt.Sequence(
                Bt.Agent("a", id: "a"),
                Bt.Agent("b", id: "b")),
            limits: new BehaviorLimits { MaxStepsPerTick = 1 });
        await AssertHasCodeAsync(tinyBudget, "AGBT010").ConfigureAwait(false);
    }

    [Test]
    public async Task Validator_Catches_VerifyBeforeMutate_Inside_Fallback_Tier2_As_AGBT007()
    {
        BehaviorTreeDefinition subtle = Bt.Tree(
            "fallback-taint",
            Bt.Sequence(
                id: "ship_seq",
                children:
                [
                    Bt.Gate("verify", id: "verify_gate", passCue: "verify.pass", failCue: "verify.fail"),
                    Bt.Fallback(
                        id: "fix_tiers",
                        children:
                        [
                            Bt.Agent("readonly-inspector", id: "tier1", mutatesWorkspace: false, doneCue: "t1.ok", failCue: "t1.fail"),
                            Bt.Agent("dotnet-expert", id: "tier2_mutator", mutatesWorkspace: true, doneCue: "t2.ok", failCue: "t2.fail"),
                        ]),
                    Bt.Await(
                        gateName: "ship",
                        id: "ship_gate",
                        requiresGates: ["verify"],
                        branches: [Bt.When("ship.ok", FlowDirective.Complete)]),
                ]));

        await AssertHasCodeAsync(subtle, "AGBT007").ConfigureAwait(false);
    }

    [Test]
    public async Task Validator_Catches_Parallel_Mutate_Vs_Verify_Race_As_AGBT008()
    {
        BehaviorTreeDefinition race = Bt.Tree(
            "parallel-race",
            Bt.Parallel(
                join: ParallelJoinMode.All,
                id: "concurrent",
                children:
                [
                    Bt.Agent("dotnet-expert", id: "writer", mutatesWorkspace: true, doneCue: "w.ok", failCue: "w.fail"),
                    Bt.Gate("verify", id: "verifier", passCue: "v.pass", failCue: "v.fail"),
                ]));

        await AssertHasCodeAsync(race, "AGBT008").ConfigureAwait(false);
    }

    [Test]
    public async Task Validator_Scales_Linearly_On_TenStage_FourRetry_Compositional_Tree()
    {
        BehaviorChild[] stages = new BehaviorChild[10];
        for (int i = 0; i < 10; i++)
        {
            string stageId = $"stage_{i}";
            stages[i] = Bt.Await(
                reason: $"stage {i}",
                id: stageId,
                counts: Bt.Counts(($"retry_{i}", Bt.Count(4, CountScope.Node, FlowDirective.Escalate))),
                branches:
                [
                    Bt.When($"retry_{i}", FlowDirective.Retry, spends: [$"retry_{i}"]),
                    Bt.When($"ok_{i}", FlowDirective.Succeed),
                ]);
        }

        BehaviorTreeDefinition big = Bt.Tree("ten-by-four", Bt.Sequence(id: "root", children: stages));
        // Warm up JIT and coverage instrumentation before measuring linear validation time.
        _ = BehaviorTreeValidator.Validate(big);

        Stopwatch sw = Stopwatch.StartNew();
        BehaviorValidationReport report = BehaviorTreeValidator.Validate(big);
        sw.Stop();

        await Assert.That(report.IsValid).IsTrue();
        await Assert.That(report.MaxTickStepBound).IsGreaterThan(0);
        await Assert.That(sw.Elapsed).IsLessThan(TimeSpan.FromMilliseconds(500));
    }

    [Test]
    public async Task CapabilityBinder_Sets_MutatesWorkspace_From_Predicate_Across_Tree_And_Nodes()
    {
        BehaviorTreeDefinition source = Bt.Tree(
            "bind-test",
            Bt.Sequence(
                id: "root",
                children:
                [
                    Bt.Agent("planner-agent", id: "plan"),
                    Bt.Fallback(id: "fb", children: [Bt.Agent("dotnet-expert", id: "code")]),
                    Bt.Use("shared"),
                ]),
            ("shared", Bt.Agent("release-agent", id: "release")));

        BehaviorTreeDefinition bound = BehaviorTreeCapabilityBinder.ApplyAgentCapabilities(
            source,
            static slug => string.Equals(slug, "dotnet-expert", StringComparison.Ordinal)
                || string.Equals(slug, "release-agent", StringComparison.Ordinal));

        SequenceNode rootSeq = (SequenceNode)bound.Root;
        AgentNode plan = (AgentNode)rootSeq.Children[0].InlineNode!;
        FallbackNode fb = (FallbackNode)rootSeq.Children[1].InlineNode!;
        AgentNode code = (AgentNode)fb.Children[0].InlineNode!;
        AgentNode release = (AgentNode)bound.Nodes["shared"];

        await Assert.That(plan.MutatesWorkspace).IsFalse();
        await Assert.That(code.MutatesWorkspace).IsTrue();
        await Assert.That(release.MutatesWorkspace).IsTrue();
    }

    [Test]
    public async Task Validator_Reports_AGBT012_For_Invalid_Node_Placement()
    {
        BehaviorTreeDefinition strictWithoutTarget = Bt.Tree(
            "strict-no-target",
            Bt.Agent("coder", placement: new NodePlacementSpec { StrictTarget = true }));
        await AssertHasCodeAsync(strictWithoutTarget, "AGBT012").ConfigureAwait(false);

        BehaviorTreeDefinition blankTag = Bt.Tree(
            "blank-tag",
            Bt.Agent("coder", placement: new NodePlacementSpec { PlacementTags = ["gpu", " "] }));
        await AssertHasCodeAsync(blankTag, "AGBT012").ConfigureAwait(false);

        BehaviorTreeDefinition blankCap = Bt.Tree(
            "blank-cap",
            Bt.Gate("verify", placement: new NodePlacementSpec { RequiredHostCapabilities = [string.Empty] }));
        await AssertHasCodeAsync(blankCap, "AGBT012").ConfigureAwait(false);

        BehaviorTreeDefinition valid = Bt.Tree(
            "valid-placement",
            Bt.Sequence(
                Bt.Agent(
                    "coder",
                    id: "code",
                    placement: new NodePlacementSpec
                    {
                        TargetWorkerId = new WorkerId("worker-1"),
                        StrictTarget = true,
                        PlacementTags = ["linux"],
                        RequiredHostCapabilities = ["dotnet-10"],
                    }),
                Bt.Gate(
                    "verify",
                    id: "verify",
                    placement: new NodePlacementSpec
                    {
                        PlacementTags = ["ci"],
                    })));
        BehaviorValidationReport report = BehaviorTreeValidator.Validate(valid);
        await Assert.That(report.IsValid).IsTrue();
        await Assert.That(report.Problems.Count).IsEqualTo(0);
    }

    private static async Task AssertHasCodeAsync(BehaviorTreeDefinition definition, string expectedCode)
    {
        BehaviorValidationReport report = BehaviorTreeValidator.Validate(definition);
        await Assert.That(report.IsValid).IsFalse();
        await Assert.That(report.Problems.Any(p => string.Equals(p.Code, expectedCode, StringComparison.Ordinal))).IsTrue()
            .Because($"Expected diagnostic '{expectedCode}', got: {string.Join(", ", report.Problems.Select(static p => $"{p.Code}:{p.Message}"))}");
    }
}
