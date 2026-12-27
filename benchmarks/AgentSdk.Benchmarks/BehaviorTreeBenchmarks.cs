using AgentSdk.BehaviorTree;
using BenchmarkDotNet.Attributes;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class BehaviorTreeBenchmarks
{
    private BehaviorTreeEngine _engine = null!;
    private BehaviorTreeDefinition _flow = null!;
    private BehaviorInput[] _dynamicInputs = [];
    private string[] _generatedCues = [];

    [GlobalSetup]
    public void Setup()
    {
        _engine = new BehaviorTreeEngine();
        _flow = SoftwareFactoryFlows.CreateIssueToPrFlow(
            maxVerifyRetries: 3,
            maxReviewRetries: 2,
            initialBudgetUsd: 10.0m);

        // Canonical 21-event Issue-to-PR fold including park/resume, plan revision,
        // verification retry, parallel code/security review retry, and final ship.
        string[] cues =
        [
            "PARK",
            "RESUME",
            "triage.ready",
            "plan.submitted",
            "gate.revise",
            "plan.submitted",
            "gate.approved",
            "work.ok",
            "verify.fail",
            "work.ok",
            "verify.fail",
            "work.ok",
            "verify.pass",
            "review.changes_requested",
            "work.ok",
            "verify.pass",
            "code_review.approved",
            "security_audit.approved",
            "PARK",
            "RESUME",
            "gate.approved",
        ];

        _generatedCues = cues;
        _dynamicInputs = Array.ConvertAll(cues, static cue => new BehaviorInput(cue));
    }

    [Benchmark(Baseline = true)]
    public BehaviorState DynamicEngineFold21Events()
    {
        (BehaviorState state, _) = _engine.Start(_flow, initialBudgetUsd: 10.0m);
        BehaviorInput[] inputs = _dynamicInputs;
        for (int i = 0; i < inputs.Length; i++)
        {
            state = _engine.Step(_flow, state, inputs[i]).NextState;
        }

        return state;
    }

    [Benchmark]
    public IssueToPrGeneratedBenchFlow.GeneratedState GeneratedStructFold21Events()
    {
        (IssueToPrGeneratedBenchFlow.GeneratedState state, _) =
            IssueToPrGeneratedBenchFlow.StartStruct(initialBudgetUsd: 10.0m);
        string[] cues = _generatedCues;
        for (int i = 0; i < cues.Length; i++)
        {
            state = IssueToPrGeneratedBenchFlow.StepStruct(in state, cues[i]).NextState;
        }

        return state;
    }

    [Benchmark]
    public BehaviorValidationReport ValidateIssueToPr() =>
        BehaviorTreeValidator.Validate(_flow);
}
