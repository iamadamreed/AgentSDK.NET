using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Statechart.Tests;

public sealed class StatechartEngineTests
{
    [Test]
    public async Task Compound_Hierarchy_Drills_Down_On_Entry_And_Bubbles_Events_To_Ancestor()
    {
        MachineDefinition definition = new MachineBuilder("compound-test", "1.0.0")
            .WithInitialState("Work")
            .AddCompound("Work", initialChildId: "SubA")
            .AddAtomic("SubA", parentId: "Work")
            .AddAtomic("SubB", parentId: "Work")
            .AddFinal("Aborted")
            .AddTransition("SubA", "next", "SubB")
            .AddTransition("Work", "abort", "Aborted")
            .Build();

        StatechartEngine engine = new();
        MachineState state = engine.CreateInitialState(definition, initialBudgetUsd: 5.0m);

        // Drilling into compound Work enters initial child SubA.
        await Assert.That(state.ActiveLeafIds).Contains("SubA");
        await Assert.That(state.ActiveLeafIds.Count).IsEqualTo(1);

        MachineTransitionResult stepped = engine.Step(definition, state, new MachineInput("next"));
        await Assert.That(stepped.WasRejected).IsFalse();
        await Assert.That(stepped.NextState.ActiveLeafIds).Contains("SubB");

        // Bubbling: event 'abort' defined on compound ancestor 'Work' exits leaf 'SubB'.
        MachineTransitionResult aborted = engine.Step(definition, stepped.NextState, new MachineInput("abort"));
        await Assert.That(aborted.WasRejected).IsFalse();
        await Assert.That(aborted.NextState.ActiveLeafIds).Contains("Aborted");
        await Assert.That(aborted.NextState.IsCompleted).IsTrue();
    }

    [Test]
    public async Task Parallel_ReviewFanOut_Automatically_Joins_When_Both_Regions_Reach_Final()
    {
        MachineDefinition definition = SoftwareFactoryMachines.CreateIssueToPrMachine();
        StatechartEngine engine = new();
        MachineState state = engine.CreateInitialState(definition, initialBudgetUsd: 10.0m);

        state = engine.Step(definition, state, new MachineInput("triage.ready")).NextState;
        state = engine.Step(definition, state, new MachineInput("plan.submitted", AddedArtifacts: ["PLAN.md"])).NextState;
        state = engine.Step(definition, state, new MachineInput("gate.approved")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("TaskImplement");

        state = engine.Step(definition, state, new MachineInput("work.ok")).NextState;
        await Assert.That(state.ActiveLeafIds).Contains("TaskVerifyGate");

        MachineTransitionResult enterParallel = engine.Step(definition, state, new MachineInput("verify.pass"));
        await Assert.That(enterParallel.WasRejected).IsFalse();
        await Assert.That(enterParallel.NextState.ActiveLeafIds.Count).IsEqualTo(2);
        await Assert.That(enterParallel.NextState.ActiveLeafIds).Contains("CodeReview");
        await Assert.That(enterParallel.NextState.ActiveLeafIds).Contains("SecurityAudit");

        // Completing only CodeReview keeps SecurityAudit active.
        MachineTransitionResult halfDone = engine.Step(definition, enterParallel.NextState, new MachineInput("code_review.approved"));
        await Assert.That(halfDone.WasRejected).IsFalse();
        await Assert.That(halfDone.NextState.ActiveLeafIds).Contains("CodeReviewDone");
        await Assert.That(halfDone.NextState.ActiveLeafIds).Contains("SecurityAudit");

        // Completing SecurityAudit triggers automatic @done.ReviewFanOut join to ShipGate.
        MachineTransitionResult joined = engine.Step(definition, halfDone.NextState, new MachineInput("security_audit.approved"));
        await Assert.That(joined.WasRejected).IsFalse();
        await Assert.That(joined.NextState.ActiveLeafIds.Count).IsEqualTo(1);
        await Assert.That(joined.NextState.ActiveLeafIds).Contains("ShipGate");
        await Assert.That(joined.NextState.Context.PassedGates).Contains("ReviewFanOut");
        await Assert.That(joined.Effects.OfType<EvaluateGateEffect>().Any(static e => string.Equals(e.GateName, "ShipGate", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Global_Park_And_Resume_Preserves_And_Restores_Deep_History()
    {
        MachineDefinition definition = SoftwareFactoryMachines.CreateIssueToPrMachine();
        StatechartEngine engine = new();
        MachineState state = engine.CreateInitialState(definition, initialBudgetUsd: 10.0m);

        // Advance into nested parallel region where one branch already finished.
        state = engine.Step(definition, state, new MachineInput("triage.ready")).NextState;
        state = engine.Step(definition, state, new MachineInput("plan.submitted", AddedArtifacts: ["PLAN.md"])).NextState;
        state = engine.Step(definition, state, new MachineInput("gate.approved")).NextState;
        state = engine.Step(definition, state, new MachineInput("work.ok")).NextState;
        state = engine.Step(definition, state, new MachineInput("verify.pass")).NextState;
        state = engine.Step(definition, state, new MachineInput("code_review.approved")).NextState;

        HashSet<string> expectedDeepLeaves = new(state.ActiveLeafIds, StringComparer.Ordinal);
        await Assert.That(expectedDeepLeaves).Contains("CodeReviewDone");
        await Assert.That(expectedDeepLeaves).Contains("SecurityAudit");

        // Park globally.
        MachineTransitionResult parked = engine.Step(definition, state, new MachineInput("PARK"));
        await Assert.That(parked.WasRejected).IsFalse();
        await Assert.That(parked.NextState.ActiveLeafIds).Contains("Parked");
        await Assert.That(parked.NextState.ParkedFromStateId).IsNotNull();
        await Assert.That(parked.Effects.OfType<ParkForHumanEffect>().Count()).IsEqualTo(1);

        // Non-RESUME events are rejected while parked; legal events is strictly ["RESUME"].
        IReadOnlyList<string> parkedLegal = engine.GetLegalEvents(definition, parked.NextState);
        await Assert.That(parkedLegal.Count).IsEqualTo(1);
        await Assert.That(parkedLegal[0]).IsEqualTo("RESUME");

        ChoiceEvaluationResult rejectedWhileParked = engine.EvaluateChoice(
            definition,
            parked.NextState,
            new MachineInput("security_audit.approved"));
        await Assert.That(rejectedWhileParked.Accepted).IsFalse();
        await Assert.That(rejectedWhileParked.GuardError).IsNotNull();
        await Assert.That(rejectedWhileParked.LegalEvents).Contains("RESUME");

        // Resume restores the exact deep leaves (CodeReviewDone + SecurityAudit).
        MachineTransitionResult resumed = engine.Step(definition, parked.NextState, new MachineInput("RESUME"));
        await Assert.That(resumed.WasRejected).IsFalse();
        await Assert.That(resumed.NextState.ParkedFromStateId).IsNull();
        await Assert.That(resumed.NextState.ActiveLeafIds.SetEquals(expectedDeepLeaves)).IsTrue();

        // Completing the remaining branch immediately auto-joins into ShipGate.
        MachineTransitionResult afterJoin = engine.Step(definition, resumed.NextState, new MachineInput("security_audit.approved"));
        await Assert.That(afterJoin.NextState.ActiveLeafIds).Contains("ShipGate");
    }

    [Test]
    public async Task EvaluateChoice_Returns_Exact_GuardError_And_LegalEvents_On_Failure()
    {
        MachineDefinition definition = SoftwareFactoryMachines.CreateIssueToPrMachine(
            maxVerifyRetries: 1,
            maxReviewRetries: 1,
            initialBudgetUsd: 5.0m);
        StatechartEngine engine = new();
        MachineState state = engine.CreateInitialState(definition, initialBudgetUsd: 5.0m);

        state = engine.Step(definition, state, new MachineInput("triage.ready")).NextState;
        state = engine.Step(definition, state, new MachineInput("plan.submitted", AddedArtifacts: ["PLAN.md"])).NextState;
        state = engine.Step(definition, state, new MachineInput("gate.approved")).NextState;
        state = engine.Step(definition, state, new MachineInput("work.ok")).NextState;

        // First verify failure is allowed (verify_retry: 0 -> 1).
        ChoiceEvaluationResult firstRetry = engine.EvaluateChoice(definition, state, new MachineInput("verify.fail"));
        await Assert.That(firstRetry.Accepted).IsTrue();
        await Assert.That(firstRetry.NextStateId).IsEqualTo("TaskImplement");
        await Assert.That(firstRetry.GuardError).IsNull();

        state = engine.Step(definition, state, new MachineInput("verify.fail")).NextState;
        state = engine.Step(definition, state, new MachineInput("work.ok")).NextState;

        // Second verify failure violates MaxRetries=1 guard; LegalEvents excludes verify.fail.
        ChoiceEvaluationResult exhausted = engine.EvaluateChoice(definition, state, new MachineInput("verify.fail"));
        await Assert.That(exhausted.Accepted).IsFalse();
        await Assert.That(exhausted.NextStateId).IsNull();
        await Assert.That(exhausted.GuardError).IsNotNull();
        await Assert.That(exhausted.GuardError!).Contains("verify_retry", StringComparison.Ordinal);
        await Assert.That(exhausted.LegalEvents).Contains("verify.pass");
        await Assert.That(exhausted.LegalEvents).Contains("verify.escalated");
        await Assert.That(exhausted.LegalEvents).Contains("PARK");
        await Assert.That(exhausted.LegalEvents.Contains("verify.fail", StringComparer.Ordinal)).IsFalse();
    }

    [Test]
    public async Task Json_IR_RoundTrip_Preserves_Definition_State_Input_And_Result()
    {
        MachineDefinition original = SoftwareFactoryMachines.CreateIssueToPrMachine();
        string definitionJson = MachineJsonSerializer.Serialize(original);
        MachineDefinition roundTripped = MachineJsonSerializer.DeserializeDefinition(definitionJson);

        await Assert.That(roundTripped.Id).IsEqualTo(original.Id);
        await Assert.That(roundTripped.Version).IsEqualTo(original.Version);
        await Assert.That(roundTripped.InitialStateId).IsEqualTo(original.InitialStateId);
        await Assert.That(roundTripped.GlobalParkEvent).IsEqualTo(original.GlobalParkEvent);
        await Assert.That(roundTripped.GlobalResumeEvent).IsEqualTo(original.GlobalResumeEvent);
        await Assert.That(roundTripped.States.Count).IsEqualTo(original.States.Count);
        await Assert.That(roundTripped.Transitions.Count).IsEqualTo(original.Transitions.Count);

        StatechartEngine engine = new();
        MachineState initial = engine.CreateInitialState(roundTripped, initialBudgetUsd: 7.5m);
        string stateJson = MachineJsonSerializer.SerializeState(initial);
        MachineState deserializedState = MachineJsonSerializer.DeserializeState(stateJson);
        await Assert.That(deserializedState.ActiveLeafIds.SetEquals(initial.ActiveLeafIds)).IsTrue();
        await Assert.That(deserializedState.Context.RemainingBudgetUsd).IsEqualTo(7.5m);

        MachineInput input = new("triage.ready", PayloadJson: """{"issue":42}""", AddedArtifacts: ["BRIEF.md"]);
        string inputJson = MachineJsonSerializer.SerializeInput(input);
        MachineInput deserializedInput = MachineJsonSerializer.DeserializeInput(inputJson);
        await Assert.That(deserializedInput.EventName).IsEqualTo("triage.ready");
        await Assert.That(deserializedInput.PayloadJson).IsEqualTo("""{"issue":42}""");

        MachineTransitionResult result = engine.Step(roundTripped, deserializedState, deserializedInput);
        string resultJson = MachineJsonSerializer.SerializeResult(result);
        MachineTransitionResult deserializedResult = MachineJsonSerializer.DeserializeResult(resultJson);
        await Assert.That(deserializedResult.WasRejected).IsFalse();
        await Assert.That(deserializedResult.NextState.ActiveLeafIds).Contains("Plan");
        await Assert.That(deserializedResult.Effects.Count).IsEqualTo(result.Effects.Count);
    }

    [Test]
    public async Task Mermaid_Export_Renders_Hierarchy_Parallel_Regions_And_Guards()
    {
        MachineDefinition definition = SoftwareFactoryMachines.CreateIssueToPrMachine();
        string mermaid = MermaidStatechartExporter.Export(definition);

        await Assert.That(mermaid).Contains("stateDiagram-v2", StringComparison.Ordinal);
        await Assert.That(mermaid).Contains("[*] --> Intake", StringComparison.Ordinal);
        await Assert.That(mermaid).Contains("state DispatchTasks {", StringComparison.Ordinal);
        await Assert.That(mermaid).Contains("state ReviewFanOut {", StringComparison.Ordinal);
        await Assert.That(mermaid).Contains("--", StringComparison.Ordinal);
        await Assert.That(mermaid).Contains("Done --> [*]", StringComparison.Ordinal);
        await Assert.That(mermaid).Contains("guard:", StringComparison.Ordinal);
        await Assert.That(mermaid).Contains("gate:TaskVerifyGate", StringComparison.Ordinal);
    }
}
