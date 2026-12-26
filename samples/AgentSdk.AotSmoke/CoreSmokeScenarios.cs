using System.Text.Json;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Session;
using AgentSdk.StageGates;
using AgentSdk.Statechart;

namespace AgentSdk.AotSmoke;

internal static class CoreSmokeScenarios
{
    public static void VerifyJsonRoundTrip(SessionId sessionId, DateTimeOffset timestamp)
    {
        AgentEvent original = new TurnEvent
        {
            SessionId = sessionId,
            Sequence = 2,
            JournalEpoch = "j1",
            WorkerEpoch = 1,
            AgentEpoch = 1,
            SourceTimestampUtc = timestamp,
            PublishedAtUtc = timestamp,
            EventId = "evt-aot-roundtrip",
            TurnId = "turn-1",
            IsCompleted = true,
            Outcome = TurnOutcome.Success,
            StopReason = "end_turn",
            DurationMs = 42,
        };

        string json = JsonSerializer.Serialize(original, AgentSdkJsonContext.Default.AgentEvent);
        AgentEvent? deserialized = JsonSerializer.Deserialize(json, AgentSdkJsonContext.Default.AgentEvent);

        if (deserialized is not TurnEvent roundTripped
            || !string.Equals(roundTripped.TurnId, "turn-1", StringComparison.Ordinal)
            || roundTripped.Outcome != TurnOutcome.Success
            || roundTripped.Sequence != 2)
        {
            throw new InvalidOperationException("Polymorphic TurnEvent JSON round-trip failed.");
        }
    }

    public static void VerifySessionFold(SessionId sessionId, DateTimeOffset timestamp)
    {
        SessionSnapshot initial = new()
        {
            SessionId = sessionId,
            Provider = AgentProviderId.Claude,
            UpdatedAtUtc = timestamp,
        };

        AgentEvent[] events =
        [
            new TurnEvent
            {
                SessionId = sessionId,
                Sequence = 1,
                JournalEpoch = "j1",
                SourceTimestampUtc = timestamp,
                PublishedAtUtc = timestamp,
                EventId = "evt-turn-start",
                TurnId = "turn-1",
                IsCompleted = false,
            },
            new TurnEvent
            {
                SessionId = sessionId,
                Sequence = 2,
                JournalEpoch = "j1",
                SourceTimestampUtc = timestamp.AddSeconds(1),
                PublishedAtUtc = timestamp.AddSeconds(1),
                EventId = "evt-turn-end",
                TurnId = "turn-1",
                IsCompleted = true,
                Outcome = TurnOutcome.Success,
                StopReason = "end_turn",
            },
        ];

        SessionSnapshot folded = SessionFold.Replay(initial, events);
        if (folded.CompletedTurns != 1 || folded.LastSequence != 2 || folded.State != SessionState.WarmIdle)
        {
            throw new InvalidOperationException("SessionFold.Replay produced an unexpected snapshot.");
        }
    }

    public static void VerifyToolPolicyCompiler()
    {
        ToolPolicyCompiler compiler = new();
        ToolPolicySpec spec = new()
        {
            Allowed = [ToolCapability.FileRead, ToolCapability.FileSearch],
            ReadOnlyWorkspace = true,
        };

        CompiledLaunchToolPolicy compiled = compiler.Compile(AgentProviderId.Claude, spec);
        if (compiled.AllowedTools.Count == 0 || compiled.DisallowedTools.Count == 0 || !compiled.ReadOnlyWorkspace)
        {
            throw new InvalidOperationException("ToolPolicyCompiler.Compile produced an unexpected policy.");
        }
    }

    public static void VerifyStatechart()
    {
        MachineDefinition machine = SoftwareFactoryMachines.CreateIssueToPrMachine();
        StatechartEngine engine = new();
        StatechartPathChecker checker = new(engine);

        PathCheckReport report = checker.Check(machine);
        if (!report.IsValid || report.ExploredStates == 0)
        {
            throw new InvalidOperationException("StatechartPathChecker.Check reported violations.");
        }

        MachineState initial = engine.CreateInitialState(machine, initialBudgetUsd: 10.0m);
        MachineTransitionResult step = engine.Step(machine, initial, new MachineInput("triage.ready"));
        if (step.WasRejected)
        {
            throw new InvalidOperationException($"StatechartEngine.Step rejected transition: {step.RejectionReason}");
        }
    }

    public static async Task VerifyDiffRatchetStageGateAsync()
    {
        DiffRatchetStageGate gate = new(protectedPaths: ["Directory.Build.props"]);
        StageGateContext context = new()
        {
            WorkingDirectory = "workspace",
            ChangedPaths = ["src/Example.cs"],
            CandidateDiffText = "+// clean change\n",
        };

        GateVerdict verdict = await gate.EvaluateAsync(context).ConfigureAwait(false);
        if (verdict.Status != GateStatus.Passed)
        {
            throw new InvalidOperationException($"DiffRatchetStageGate returned unexpected status: {verdict.Status}");
        }
    }
}
