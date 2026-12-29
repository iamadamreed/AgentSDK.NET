using AgentSdk.Abstractions.Identifiers;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.BehaviorTree.Tests;

public sealed class BehaviorTreeDiagnosticsTests
{
    [Test]
    public async Task Renderer_Produces_BoxDrawing_Directions_ExpandOnce_And_Live_Annotations()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "render-flow",
            Bt.Sequence(
                id: "root",
                children:
                [
                    Bt.Use("helper", id: "call_1"),
                    Bt.Use("helper", id: "call_2"),
                ]),
            ("helper", Bt.Gate("lint", id: "lint", passCue: "lint.pass", failCue: "lint.fail")));

        string rendered = BehaviorTreeRenderer.Render(
            def,
            annotateAddress: static addr => addr.Contains("lint", StringComparison.Ordinal) ? "[ACTIVE]" : null);

        await Assert.That(rendered).Contains("├─", StringComparison.Ordinal);
        await Assert.That(rendered).Contains("└─", StringComparison.Ordinal);
        await Assert.That(rendered).Contains("[ACTIVE]", StringComparison.Ordinal);
        await Assert.That(rendered.Contains('▸', StringComparison.Ordinal) || rendered.Contains("helper", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task Differ_Reports_Changes_Between_Incumbent_And_Candidate_Flows()
    {
        BehaviorTreeDefinition incumbent = SoftwareFactoryFlows.CreateIssueToPrFlow(maxVerifyRetries: 2);
        BehaviorTreeDefinition candidate = SoftwareFactoryFlows.CreateIssueToPrFlow(maxVerifyRetries: 4) with
        {
            Version = "1.1.0",
        };

        BehaviorDiffReport diff = BehaviorTreeDiffer.Diff(incumbent, candidate);
        await Assert.That(diff.HasChanges).IsTrue();
        await Assert.That(diff.Entries.Count).IsGreaterThan(0);

        BehaviorDiffReport sameDiff = BehaviorTreeDiffer.Diff(incumbent, incumbent);
        await Assert.That(sameDiff.HasChanges).IsFalse();
        await Assert.That(sameDiff.Entries.Count).IsEqualTo(0);
    }

    [Test]
    public async Task MermaidExporter_Emits_Flowchart_For_Factory_Flow()
    {
        BehaviorTreeDefinition def = SoftwareFactoryFlows.CreateIssueToPrFlow();
        string mermaid = MermaidBehaviorTreeExporter.Export(def);

        await Assert.That(mermaid).Contains("flowchart", StringComparison.OrdinalIgnoreCase);
        await Assert.That(mermaid).Contains("TaskVerifyGate", StringComparison.Ordinal);
    }

    [Test]
    public async Task Simulator_Evaluates_Golden_Corpus_Pass_And_Fail()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "sim-flow",
            Bt.Sequence(
                id: "root",
                children:
                [
                    Bt.Agent("coder", id: "code", doneCue: "work.ok", failCue: "work.fail"),
                    Bt.Gate("verify", id: "verify", passCue: "verify.pass", failCue: "verify.fail"),
                ]));

        BehaviorSimulationCase[] cases =
        [
            new(
                Name: "happy-path",
                Inputs: [new BehaviorInput("work.ok"), new BehaviorInput("verify.pass")],
                ExpectedTerminalOutcome: "done",
                ExpectedPassedGates: ["verify"]),
            new(
                Name: "intentional-mismatch",
                Inputs: [new BehaviorInput("work.ok")],
                ExpectedTerminalOutcome: "done"),
        ];

        BehaviorSimulationReport report = BehaviorTreeSimulator.Simulate(def, cases, initialBudgetUsd: 5.0m);
        await Assert.That(report.Results.Count).IsEqualTo(2);
        await Assert.That(report.Results[0].Passed).IsTrue();
        await Assert.That(report.Results[1].Passed).IsFalse();
        await Assert.That(report.AllPassed).IsFalse();
    }

    [Test]
    public async Task BehaviorTreeTap_Records_Calls_Disarms_On_Substitute_Fault_And_Closes_On_Budget()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "tap-flow",
            Bt.Agent("coder", id: "code", doneCue: "work.ok", failCue: "work.fail"));
        BehaviorTreeEngine engine = new();
        (BehaviorState start, _) = engine.Start(def);

        using (BehaviorTreeTap tap = BehaviorTreeTap.Begin(static _ => throw new InvalidOperationException("shadow boom")))
        {
            _ = engine.Step(def, start, new BehaviorInput("work.ok"));
            await Assert.That(tap.Calls.Count).IsEqualTo(1);
            await Assert.That(tap.SubstituteFault).IsNotNull();

            // After first fault the substitute disarms while primary execution continues safely.
            BehaviorStepResult<BehaviorState> second = engine.Step(def, start, new BehaviorInput("work.ok"));
            await Assert.That(second.NextState.IsCompleted).IsTrue();
            await Assert.That(tap.Calls.Count).IsEqualTo(2);
        }

        using (BehaviorTreeTap okTap = BehaviorTreeTap.Begin(static call => call with
        {
            Result = new BehaviorStepResult<BehaviorState>(call.InputState, [], [], 1, WasRejected: false),
        }))
        {
            BehaviorStepResult<BehaviorState> substituted = engine.Step(def, start, new BehaviorInput("work.ok"));
            await Assert.That(substituted.NextState.IsCompleted).IsFalse();
            await Assert.That(okTap.SubstituteFault).IsNull();
            await Assert.That(okTap.Answers.Count).IsEqualTo(1);
        }

        BehaviorTreeDefinition tinyDef = Bt.Tree(
            "tap-budget-flow",
            Bt.Sequence(
                id: "seq",
                children:
                [
                    Bt.Agent("coder", id: "code", doneCue: "work.ok", failCue: "work.fail"),
                    Bt.Directive(FlowDirective.Succeed, id: "noop"),
                    Bt.Agent("reviewer", id: "rev", doneCue: "rev.ok", failCue: "rev.fail"),
                ])) with
        {
            Limits = new BehaviorLimits { MaxStepsPerTick = 2 },
        };
        (BehaviorState tinyStart, _) = engine.Start(tinyDef);
        using (BehaviorTreeTap budgetTap = BehaviorTreeTap.Begin())
        {
            _ = engine.Step(tinyDef, tinyStart, new BehaviorInput("work.ok"));
            await Assert.That(budgetTap.BudgetExceeded).IsTrue();
        }
    }

    [Test]
    public async Task Renderer_And_Differ_Handle_NodePlacementSpec_And_Preserve_Output_When_Null()
    {
        BehaviorTreeDefinition plain = BuildDiagnosticPlacementFlow(null, null);
        BehaviorTreeDefinition emptyPlacement = BuildDiagnosticPlacementFlow(new NodePlacementSpec(), new NodePlacementSpec());
        BehaviorTreeDefinition placed = BuildDiagnosticPlacementFlow(
            new NodePlacementSpec
            {
                TargetWorkerId = new WorkerId("w-1"),
                StrictTarget = true,
                PlacementTags = ["gpu", "fast"],
                RequiredHostCapabilities = ["cuda"],
            },
            new NodePlacementSpec { PlacementTags = ["ci"] });
        BehaviorTreeDefinition nonStrict = BuildDiagnosticPlacementFlow(
            new NodePlacementSpec
            {
                TargetWorkerId = new WorkerId("w-1"),
                StrictTarget = false,
                PlacementTags = ["gpu", "fast"],
                RequiredHostCapabilities = ["cuda"],
            },
            new NodePlacementSpec { PlacementTags = ["ci"] });

        string plainRendered = BehaviorTreeRenderer.Render(plain);
        await Assert.That(plainRendered).DoesNotContain("[placement:", StringComparison.Ordinal);
        await Assert.That(BehaviorTreeRenderer.Render(emptyPlacement)).IsEqualTo(plainRendered);

        string placedRendered = BehaviorTreeRenderer.Render(placed);
        await Assert.That(placedRendered).Contains("[placement: worker=w-1 (strict); tags=gpu, fast; caps=cuda]", StringComparison.Ordinal);
        await Assert.That(placedRendered).Contains("[placement: tags=ci]", StringComparison.Ordinal);

        BehaviorDiffReport addedDiff = BehaviorTreeDiffer.Diff(plain, placed);
        await Assert.That(addedDiff.HasChanges).IsTrue();
        await Assert.That(addedDiff.Entries.Any(static e => e.Detail.Contains("placement=", StringComparison.Ordinal))).IsTrue();

        BehaviorDiffReport toggledDiff = BehaviorTreeDiffer.Diff(placed, nonStrict);
        await Assert.That(toggledDiff.HasChanges).IsTrue();
        await Assert.That(toggledDiff.Entries.Count).IsEqualTo(1);
    }

    private static BehaviorTreeDefinition BuildDiagnosticPlacementFlow(
        NodePlacementSpec? agentPlacement,
        NodePlacementSpec? gatePlacement) => Bt.Tree(
            "placement-diag",
            Bt.Sequence(
                id: "root",
                children:
                [
                    Bt.Agent("coder", id: "code", placement: agentPlacement),
                    Bt.Gate("verify", id: "verify", placement: gatePlacement),
                ]));
}
