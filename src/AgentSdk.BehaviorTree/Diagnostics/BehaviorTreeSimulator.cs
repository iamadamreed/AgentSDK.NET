namespace AgentSdk.BehaviorTree;

/// <summary>
/// Pure offline golden-case simulator for verifying <see cref="BehaviorTreeDefinition"/> genomes.
/// </summary>
public static class BehaviorTreeSimulator
{
    /// <summary>
    /// Replays each <see cref="BehaviorSimulationCase"/> against <paramref name="definition"/> with zero I/O.
    /// </summary>
    public static BehaviorSimulationReport Simulate(
        BehaviorTreeDefinition definition,
        IReadOnlyList<BehaviorSimulationCase> cases,
        decimal initialBudgetUsd = 10.0m,
        IBehaviorTreeEngine? engine = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(cases);

        IBehaviorTreeEngine activeEngine = engine ?? new BehaviorTreeEngine();
        List<BehaviorSimulationCaseResult> results = new(cases.Count);
        bool allPassed = true;

        for (int i = 0; i < cases.Count; i++)
        {
            BehaviorSimulationCaseResult caseResult = RunCase(definition, cases[i], initialBudgetUsd, activeEngine);
            results.Add(caseResult);
            allPassed &= caseResult.Passed;
        }

        return new BehaviorSimulationReport(allPassed, results);
    }

    private static BehaviorSimulationCaseResult RunCase(
        BehaviorTreeDefinition definition,
        BehaviorSimulationCase testCase,
        decimal initialBudgetUsd,
        IBehaviorTreeEngine engine)
    {
        (BehaviorState state, IReadOnlyList<BehaviorEffect> startEffects) =
            engine.Start(definition, initialBudgetUsd);
        int totalEffects = startEffects.Count;

        for (int i = 0; i < testCase.Inputs.Count; i++)
        {
            BehaviorStepResult<BehaviorState> step = engine.Step(definition, state, testCase.Inputs[i]);
            state = step.NextState;
            totalEffects += step.Effects.Count;
        }

        string? failure = VerifyExpectations(testCase, state);
        return new BehaviorSimulationCaseResult(testCase.Name, failure is null, failure, state, totalEffects);
    }

    private static string? VerifyExpectations(BehaviorSimulationCase testCase, BehaviorState state)
    {
        if (testCase.ExpectedTerminalOutcome is not null &&
            !string.Equals(state.TerminalOutcome, testCase.ExpectedTerminalOutcome, StringComparison.Ordinal))
        {
            return $"Expected terminal outcome '{testCase.ExpectedTerminalOutcome}', got '{state.TerminalOutcome ?? "<none>"}'.";
        }

        if (testCase.ExpectedActiveLeaves is not null)
        {
            HashSet<string> actual = new(state.ActiveLeaves.Select(static l => l.LeafId), StringComparer.Ordinal);
            HashSet<string> expected = new(testCase.ExpectedActiveLeaves, StringComparer.Ordinal);
            if (!actual.SetEquals(expected))
            {
                return $"Expected active leaves [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].";
            }
        }

        if (testCase.ExpectedPassedGates is not null)
        {
            HashSet<string> expected = new(testCase.ExpectedPassedGates, StringComparer.Ordinal);
            if (!expected.IsSubsetOf(state.PassedGates))
            {
                expected.ExceptWith(state.PassedGates);
                return $"Missing expected passed gates: [{string.Join(", ", expected)}].";
            }
        }

        return null;
    }
}
