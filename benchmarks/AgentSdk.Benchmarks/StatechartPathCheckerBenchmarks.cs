using AgentSdk.Statechart;
using BenchmarkDotNet.Attributes;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class StatechartPathCheckerBenchmarks
{
    private StatechartPathChecker _checker = null!;
    private MachineDefinition _machine = null!;
    private string[] _protectedTargets = [];
    private string[] _requiredGates = [];

    [GlobalSetup]
    public void Setup()
    {
        _checker = new StatechartPathChecker();
        _machine = SoftwareFactoryMachines.CreateIssueToPrMachine();
        _protectedTargets = ["Ship", "Done"];
        _requiredGates = ["TaskVerifyGate"];
    }

    [Benchmark(Baseline = true)]
    public PathCheckReport CheckIssueToPr() => _checker.Check(_machine);

    [Benchmark]
    public PathCheckReport CheckMustPassVerifyGate() =>
        _checker.CheckMustPassBefore(_machine, _protectedTargets, _requiredGates);
}
