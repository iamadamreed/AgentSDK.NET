using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Statechart.Tests;

public sealed class StatechartPathCheckerTests
{
    [Test]
    public async Task IssueToPrMachine_Passes_DeadEnd_BoundedLoop_And_RequiredGate_Checks()
    {
        MachineDefinition machine = SoftwareFactoryMachines.CreateIssueToPrMachine();
        StatechartPathChecker checker = new();

        PathCheckReport report = checker.Check(machine);
        await Assert.That(report.IsValid).IsTrue();
        await Assert.That(report.Violations.Count).IsEqualTo(0);
        await Assert.That(report.ExploredStates).IsGreaterThan(0);

        PathCheckReport gateReport = checker.CheckMustPassBefore(
            machine,
            targetStateIds: ["Ship", "Done"],
            requiredPassedGates: ["TaskVerifyGate"]);
        await Assert.That(gateReport.IsValid).IsTrue();
        await Assert.That(gateReport.Violations.Count).IsEqualTo(0);
        await Assert.That(gateReport.ExploredStates).IsGreaterThan(0);
    }

    [Test]
    public async Task PathChecker_Catches_Unbounded_Retry_Loop()
    {
        MachineDefinition unbounded = new MachineBuilder("unbounded-retry", "1.0.0")
            .WithInitialState("Implement")
            .AddAtomic("Implement")
            .AddAtomic("Verify")
            .AddFinal("Done")
            .AddTransition("Implement", "work.ok", "Verify")
            .AddTransition("Verify", "verify.fail", "Implement")
            .AddTransition("Verify", "verify.pass", "Done")
            .Build();

        StatechartPathChecker checker = new();
        PathCheckReport report = checker.Check(unbounded);

        await Assert.That(report.IsValid).IsFalse();
        await Assert.That(report.Violations.Any(static v => string.Equals(v.Code, "UnboundedCycle", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task PathChecker_Catches_Bypassed_TaskVerifyGate_Shortcut_To_Ship()
    {
        MachineDefinition bypassed = new MachineBuilder("bypassed-gate", "1.0.0")
            .WithInitialState("TaskImplement")
            .AddAtomic("TaskImplement")
            .AddAtomic("TaskVerifyGate", requiredStageGate: "TaskVerifyGate")
            .AddAtomic("Ship")
            .AddFinal("Done")
            .AddTransition("TaskImplement", "work.ok", "TaskVerifyGate")
            // Intentional unsafe shortcut bypassing TaskVerifyGate straight to Ship!
            .AddTransition("TaskImplement", "shortcut.ship", "Ship")
            .AddTransition("TaskVerifyGate", "verify.pass", "Ship", markGatePassed: "TaskVerifyGate")
            .AddTransition("Ship", "pr.merged", "Done")
            .Build();

        StatechartPathChecker checker = new();
        PathCheckReport report = checker.CheckMustPassBefore(
            bypassed,
            targetStateIds: ["Ship", "Done"],
            requiredPassedGates: ["TaskVerifyGate"]);

        await Assert.That(report.IsValid).IsFalse();
        await Assert.That(report.Violations.Any(static v =>
            string.Equals(v.Code, "MissingRequiredGate", StringComparison.Ordinal) &&
            string.Equals(v.StateId, "Ship", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task PathChecker_Catches_DeadEnd_NonFinal_State()
    {
        MachineDefinition withDeadEnd = new MachineBuilder("dead-end", "1.0.0")
            .WithInitialState("Start")
            .AddAtomic("Start")
            .AddAtomic("Trap")
            .AddFinal("Done")
            .AddTransition("Start", "go.trap", "Trap")
            .AddTransition("Start", "go.done", "Done")
            .Build();

        StatechartPathChecker checker = new();
        PathCheckReport report = checker.Check(withDeadEnd);

        await Assert.That(report.IsValid).IsFalse();
        await Assert.That(report.Violations.Any(static v =>
            string.Equals(v.Code, "DeadEnd", StringComparison.Ordinal) &&
            string.Equals(v.StateId, "Trap", StringComparison.Ordinal))).IsTrue();
    }
}
