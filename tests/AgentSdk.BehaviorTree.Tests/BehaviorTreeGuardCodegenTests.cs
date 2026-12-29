extern alias btgen;

using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using AgentSdk.Abstractions.Identifiers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.BehaviorTree.Tests;

public sealed class BehaviorTreeGuardCodegenTests
{
    [Test]
    public async Task Guarded_Flow_Emits_Bitmask_Mode_With_Native_Inline_Guards_And_Zero_Warnings()
    {
        BehaviorTreeDefinition def = BuildComprehensiveGuardedFlow();
        string generated = GenerateSingleSource(def, "ComprehensiveGuardedFlow");

        await Assert.That(generated).DoesNotContain("BehaviorTreeEngine s_engine = new();", StringComparison.Ordinal);
        await Assert.That(generated).DoesNotContain("GuardExpressionEvaluator", StringComparison.Ordinal);
        await Assert.That(generated).Contains("public readonly ulong PresentArtifacts;", StringComparison.Ordinal);
        await Assert.That(generated).Contains("state.RemainingBudgetUsd", StringComparison.Ordinal);
        await Assert.That(generated).Contains("state.PassedGates", StringComparison.Ordinal);
        await Assert.That(generated).Contains("state.PresentArtifacts", StringComparison.Ordinal);
        await Assert.That(generated).Contains("GetCount_", StringComparison.Ordinal);
        await Assert.That(generated).Contains("confidence.HasValue", StringComparison.Ordinal);
        await Assert.That(generated).Contains("inputBy", StringComparison.Ordinal);
        await Assert.That(generated).Contains("rawCue", StringComparison.Ordinal);
        await Assert.That(generated).Contains("isOwner", StringComparison.Ordinal);

        // Compile generated source strictly with Nullable=enable and warnings-as-errors.
        Assembly assembly = CompileGeneratedStrictly(def, "ComprehensiveGuardedFlow");
        await Assert.That(assembly.GetType("Sample.ComprehensiveGuardedFlow")).IsNotNull();
    }

    [Test]
    public async Task Guarded_Flow_Matches_BehaviorTreeEngine_Across_All_Branches()
    {
        BehaviorTreeDefinition def = BuildComprehensiveGuardedFlow();
        Assembly assembly = CompileGeneratedStrictly(def, "ParityGuardedFlow");
        Type reducerType = assembly.GetType("Sample.ParityGuardedFlow")!;

        BehaviorTreeEngine engine = new();
        (BehaviorState engStart, IReadOnlyList<BehaviorEffect> engStartFx) = engine.Start(def, initialBudgetUsd: 10m);

        MethodInfo startMethod = reducerType.GetMethod("StartStruct", BindingFlags.Public | BindingFlags.Static)!;
        MethodInfo stepMethod = reducerType.GetMethod(
            "StepStruct",
            BindingFlags.Public | BindingFlags.Static,
            [reducerType.GetNestedType("GeneratedState")!.MakeByRefType(), typeof(BehaviorInput)])!;
        MethodInfo serializeState = reducerType.GetMethod("SerializeState", BindingFlags.Public | BindingFlags.Static)!;
        MethodInfo deserializeState = reducerType.GetMethod("DeserializeState", BindingFlags.Public | BindingFlags.Static, [typeof(string)])!;

        object startTuple = startMethod.Invoke(null, [10m])!;
        object genState = startTuple.GetType().GetField("Item1")!.GetValue(startTuple)!;
        IReadOnlyList<BehaviorEffect> genStartFx = (IReadOnlyList<BehaviorEffect>)startTuple.GetType().GetField("Item2")!.GetValue(startTuple)!;
        await Assert.That(genStartFx.Count).IsEqualTo(engStartFx.Count);

        // Step 1: pass draft agent (produces "plan.md")
        BehaviorInput step1 = new("DRAFT_DONE");
        (engStart, genState) = await AssertParityAsync(engine, def, engStart, stepMethod, genState, step1, expectedRejected: false).ConfigureAwait(false);

        // Step 2: pass tests gate (marks gate "tests" passed)
        BehaviorInput step2 = new("TESTS_PASS");
        (engStart, genState) = await AssertParityAsync(engine, def, engStart, stepMethod, genState, step2, expectedRejected: false).ConfigureAwait(false);

        // Round-trip GeneratedState serialization and ensure PresentArtifacts & PassedGates survive!
        string json = (string)serializeState.Invoke(null, [genState])!;
        object roundTripped = deserializeState.Invoke(null, [json])!;
        await Assert.That(roundTripped).IsEqualTo(genState);
        genState = roundTripped;

        // Step 2b: test counts.spent + RETRY branch parity before APPROVE
        (engStart, genState) = await AssertParityAsync(
            engine, def, engStart, stepMethod, genState,
            new BehaviorInput("RETRY", By: "user", IsOwner: false, Confidence: 0.0),
            expectedRejected: true).ConfigureAwait(false);

        (engStart, genState) = await AssertParityAsync(
            engine, def, engStart, stepMethod, genState,
            new BehaviorInput("RETRY", By: "blocked", IsOwner: false, Confidence: 0.5),
            expectedRejected: true).ConfigureAwait(false);

        (engStart, genState) = await AssertParityAsync(
            engine, def, engStart, stepMethod, genState,
            new BehaviorInput("RETRY", By: "user", IsOwner: false, Confidence: 0.5),
            expectedRejected: false).ConfigureAwait(false);

        await AssertApproveBranchParityAsync(engine, def, engStart, stepMethod, genState).ConfigureAwait(false);
    }

    private static async Task AssertApproveBranchParityAsync(
        BehaviorTreeEngine engine,
        BehaviorTreeDefinition def,
        BehaviorState engStart,
        MethodInfo stepMethod,
        object genState)
    {
        // 2a: APPROVE with null confidence -> rejected on both engine and generated!
        (engStart, genState) = await AssertParityAsync(
            engine, def, engStart, stepMethod, genState,
            new BehaviorInput("APPROVE", By: "alice", IsOwner: true, Confidence: null, CostSpentUsd: 1m),
            expectedRejected: true).ConfigureAwait(false);

        // 2b: APPROVE with low confidence -> rejected on both!
        (engStart, genState) = await AssertParityAsync(
            engine, def, engStart, stepMethod, genState,
            new BehaviorInput("APPROVE", By: "alice", IsOwner: true, Confidence: 0.50, CostSpentUsd: 1m),
            expectedRejected: true).ConfigureAwait(false);

        // 2c: APPROVE with CostSpentUsd that drops budget below 3.0 BEFORE guard evaluation -> rejected!
        (engStart, genState) = await AssertParityAsync(
            engine, def, engStart, stepMethod, genState,
            new BehaviorInput("APPROVE", By: "alice", IsOwner: true, Confidence: 0.90, CostSpentUsd: 7.5m),
            expectedRejected: true).ConfigureAwait(false);

        // 2d: APPROVE with wrong By (null) -> rejected!
        (engStart, genState) = await AssertParityAsync(
            engine, def, engStart, stepMethod, genState,
            new BehaviorInput("APPROVE", By: null, IsOwner: true, Confidence: 0.90),
            expectedRejected: true).ConfigureAwait(false);

        // 2e: APPROVE with AddedArtifacts + CostSpentUsd = 6.5m (10 - 6.5 = 3.5 >= 3.0) -> accepted!
        //     BudgetCostUsd = 2.0m deducted after guard -> final budget = 1.5m!
        (engStart, genState) = await AssertParityAsync(
            engine, def, engStart, stepMethod, genState,
            new BehaviorInput(
                "APPROVE",
                By: "alice",
                IsOwner: true,
                Confidence: 0.80,
                CostSpentUsd: 6.5m,
                AddedArtifacts: ["extra.log"]),
            expectedRejected: false).ConfigureAwait(false);

        decimal genRemaining = (decimal)genState.GetType().GetField("RemainingBudgetUsd")!.GetValue(genState)!;
        await Assert.That(genRemaining).IsEqualTo(1.5m);
        await Assert.That(engStart.RemainingBudgetUsd).IsEqualTo(1.5m);
    }

    [Test]
    public async Task Guarded_Flow_With_AddedArtifacts_And_Multiple_Confidence_Comparisons_Matches_Engine()
    {
        BehaviorTreeDefinition def = BuildConfidenceRangeFlow();
        string generated = GenerateSingleSource(def, "ConfidenceRangeFlow");
        await Assert.That(generated).DoesNotContain("BehaviorTreeEngine s_engine = new();", StringComparison.Ordinal);

        Assembly assembly = CompileGeneratedStrictly(def, "ConfidenceRangeFlow");
        Type reducerType = assembly.GetType("Sample.ConfidenceRangeFlow")!;
        MethodInfo startMethod = reducerType.GetMethod("StartStruct", BindingFlags.Public | BindingFlags.Static)!;
        MethodInfo stepMethod = reducerType.GetMethod(
            "StepStruct",
            BindingFlags.Public | BindingFlags.Static,
            [reducerType.GetNestedType("GeneratedState")!.MakeByRefType(), typeof(BehaviorInput)])!;

        BehaviorTreeEngine engine = new();
        (BehaviorState engState, _) = engine.Start(def, initialBudgetUsd: 5m);
        object startTuple = startMethod.Invoke(null, [5m])!;
        object genState = startTuple.GetType().GetField("Item1")!.GetValue(startTuple)!;

        // Without sig.ok artifact, reflex does NOT match; confidence=null fails branch 1 and branch 2 -> rejected
        (engState, genState) = await AssertParityAsync(
            engine, def, engState, stepMethod, genState,
            new BehaviorInput("CHECK", By: "user", Confidence: null),
            expectedRejected: true).ConfigureAwait(false);

        // With sig.ok artifact and confidence in [0.4, 0.9] and escaped quote user -> reflex NOT triggered
        (engState, genState) = await AssertParityAsync(
            engine, def, engState, stepMethod, genState,
            new BehaviorInput("CHECK", By: "blocked\"user", Confidence: 0.6, AddedArtifacts: ["sig.ok"]),
            expectedRejected: true).ConfigureAwait(false);

        // With sig.ok artifact and confidence in [0.4, 0.9] and normal user -> reflex ESCALATES
        await AssertParityAsync(
            engine, def, engState, stepMethod, genState,
            new BehaviorInput("CHECK", By: "reviewer", Confidence: 0.6, AddedArtifacts: ["sig.ok"]),
            expectedRejected: false).ConfigureAwait(false);
    }

    private static BehaviorTreeDefinition BuildConfidenceRangeFlow() => new()
    {
        Id = "confidence-range-flow",
        Version = "1.0.0",
        Root = Bt.Select(
            BehaviorChild.FromNode(new RuleNode
            {
                Id = "reflex_escalate",
                When = CuePattern.FromCue("CHECK"),
                Guard = "artifacts.exists('sig.ok') && event.confidence >= 0.4 && event.confidence <= 0.9 && !(event.by == 'blocked\"user')",
                Then = FlowDirective.Escalate,
            }),
            BehaviorChild.FromNode(Bt.Await(
                id: "wait_gate",
                reason: "Waiting",
                branches:
                [
                    new RuleNode
                    {
                        Id = "accept_ok",
                        When = CuePattern.FromCue("CHECK"),
                        Guard = "event.confidence > 0.9 && event.by != 'bot'",
                        Then = FlowDirective.Complete,
                    },
                    new RuleNode
                    {
                        Id = "accept_fallback",
                        When = CuePattern.FromCue("CHECK"),
                        Guard = "event.confidence == 0.25 || event.by == 'admin'",
                        Then = FlowDirective.Complete,
                    },
                ]))),
    };

    [Test]
    public async Task Guard_With_RequiredArtifact_Rejects_Until_Produced()
    {
        BehaviorTreeDefinition def = new()
        {
            Id = "artifact-req-flow",
            Version = "1.0.0",
            Root = Bt.Select(
                BehaviorChild.FromNode(new RuleNode
                {
                    Id = "publish",
                    When = CuePattern.FromCue("PUBLISH"),
                    RequiredArtifact = "release.zip",
                    Then = FlowDirective.Complete,
                }),
                BehaviorChild.FromNode(Bt.Agent(
                    agentSlug: "builder",
                    doneCue: "BUILT",
                    id: "build",
                    producesArtifacts: ["release.zip"]))),
        };

        Assembly assembly = CompileGeneratedStrictly(def, "ArtifactReqFlow");
        Type reducerType = assembly.GetType("Sample.ArtifactReqFlow")!;
        MethodInfo startMethod = reducerType.GetMethod("StartStruct", BindingFlags.Public | BindingFlags.Static)!;
        MethodInfo stepMethod = reducerType.GetMethod(
            "StepStruct",
            BindingFlags.Public | BindingFlags.Static,
            [reducerType.GetNestedType("GeneratedState")!.MakeByRefType(), typeof(BehaviorInput)])!;

        BehaviorTreeEngine engine = new();
        (BehaviorState engState, _) = engine.Start(def);
        object startTuple = startMethod.Invoke(null, [0m])!;
        object genState = startTuple.GetType().GetField("Item1")!.GetValue(startTuple)!;

        // Before BUILT, PUBLISH is rejected on both
        (engState, genState) = await AssertParityAsync(
            engine, def, engState, stepMethod, genState,
            new BehaviorInput("PUBLISH"),
            expectedRejected: true).ConfigureAwait(false);

        // Passing AddedArtifacts: ["release.zip"] satisfies RequiredArtifact before reflex check!
        await AssertParityAsync(
            engine, def, engState, stepMethod, genState,
            new BehaviorInput("PUBLISH", AddedArtifacts: ["release.zip"]),
            expectedRejected: false).ConfigureAwait(false);
    }

    [Test]
    public async Task Guard_Referencing_CtxVar_Falls_Back_To_Engine_Delegating_Mode()
    {
        BehaviorTreeDefinition def = new()
        {
            Id = "ctx-var-flow",
            Version = "1.0.0",
            Root = Bt.Await(
                id: "wait",
                reason: "Wait for var",
                branches:
                [
                    new RuleNode
                    {
                        Id = "go",
                        When = CuePattern.FromCue("GO"),
                        Guard = "ctx.var('mode') == 'fast'",
                        Then = FlowDirective.Complete,
                    },
                ]),
        };

        string generated = GenerateSingleSource(def, "CtxVarFlow");
        await Assert.That(generated).Contains("BehaviorTreeEngine s_engine = new();", StringComparison.Ordinal);

        Assembly assembly = CompileGeneratedStrictly(def, "CtxVarFlow");
        await Assert.That(assembly.GetType("Sample.CtxVarFlow")).IsNotNull();
    }

    [Test]
    public async Task Zero_Artifact_Flow_Omits_PresentArtifacts_Field()
    {
        BehaviorTreeDefinition def = new()
        {
            Id = "no-artifact-flow",
            Version = "1.0.0",
            Root = Bt.Await(
                id: "wait",
                reason: "Wait",
                branches:
                [
                    new RuleNode
                    {
                        Id = "go",
                        When = CuePattern.FromCue("GO"),
                        Guard = "budget.remaining_usd >= 1.0 && event.by_owner",
                        Then = FlowDirective.Complete,
                    },
                ]),
        };

        string generated = GenerateSingleSource(def, "NoArtifactFlow");
        await Assert.That(generated).DoesNotContain("BehaviorTreeEngine s_engine = new();", StringComparison.Ordinal);
        await Assert.That(generated).DoesNotContain("PresentArtifacts", StringComparison.Ordinal);
    }

    [Test]
    public async Task Flow_With_More_Than_64_Artifacts_Falls_Back_To_Engine_Delegating_Mode()
    {
        string[] manyArtifacts = Enumerable.Range(0, 65).Select(static i => $"art_{i}").ToArray();
        BehaviorTreeDefinition def = new()
        {
            Id = "many-artifacts-flow",
            Version = "1.0.0",
            Root = Bt.Agent(
                agentSlug: "producer",
                doneCue: "DONE",
                id: "prod",
                producesArtifacts: manyArtifacts),
        };

        string generated = GenerateSingleSource(def, "ManyArtifactsFlow");
        await Assert.That(generated).Contains("BehaviorTreeEngine s_engine = new();", StringComparison.Ordinal);
    }

    private static BehaviorTreeDefinition BuildComprehensiveGuardedFlow() => new()
    {
        Id = "comprehensive-guarded-flow",
        Version = "1.0.0",
        Root = Bt.Sequence(
            id: "pipeline",
            counts: new Dictionary<string, BehaviorCountSpec>(StringComparer.Ordinal)
            {
                ["retries"] = Bt.Count(cap: 2, scope: CountScope.Node, exhausted: FlowDirective.Escalate),
            },
            children:
            [
                BehaviorChild.FromNode(Bt.Agent(
                    agentSlug: "drafter",
                    doneCue: "DRAFT_DONE",
                    id: "draft",
                    producesArtifacts: ["plan.md"])),
                BehaviorChild.FromNode(Bt.Gate(gateName: "tests", passCue: "TESTS_PASS", failCue: "TESTS_FAIL", id: "test_gate")),
                BehaviorChild.FromNode(Bt.Await(
                    id: "decision",
                    reason: "Approve or retry",
                    branches:
                    [
                        new RuleNode
                        {
                            Id = "fast_approve",
                            When = CuePattern.FromCue("APPROVE"),
                            RequiredArtifact = "plan.md",
                            BudgetCostUsd = 2.0m,
                            Guard = "gates.passed('tests') && artifacts.exists('plan.md') && event.by_owner && event.by == 'alice' && event.confidence >= 0.75 && budget.remaining_usd >= 3.0 && event.cue == 'APPROVE'",
                            Then = FlowDirective.Complete,
                        },
                        new RuleNode
                        {
                            Id = "retry_with_note",
                            When = CuePattern.FromCue("RETRY"),
                            Spends = ["retries"],
                            Guard = "counts.spent('retries') < 2 && !(event.confidence == 0.0) && (event.by != 'blocked' || event.by_owner)",
                            Then = FlowDirective.Retry,
                        },
                    ])),
            ]),
    };

    private static async Task<(BehaviorState EngineState, object GenState)> AssertParityAsync(
        BehaviorTreeEngine engine,
        BehaviorTreeDefinition def,
        BehaviorState engState,
        MethodInfo stepMethod,
        object genState,
        BehaviorInput input,
        bool expectedRejected)
    {
        BehaviorStepResult<BehaviorState> engRes = engine.Step(def, engState, input);

        object?[] args = [genState, input];
        object genRes = stepMethod.Invoke(null, args)!;
        Type resType = genRes.GetType();
        bool genRejected = (bool)resType.GetProperty("WasRejected")!.GetValue(genRes)!;
        object nextGenState = resType.GetProperty("NextState")!.GetValue(genRes)!;
        IReadOnlyList<BehaviorEffect> genFx = (IReadOnlyList<BehaviorEffect>)resType.GetProperty("Effects")!.GetValue(genRes)!;

        await Assert.That(engRes.WasRejected).IsEqualTo(expectedRejected);
        await Assert.That(genRejected).IsEqualTo(expectedRejected);
        await Assert.That(genFx.Select(static f => f.GetType()).SequenceEqual(engRes.Effects.Select(static f => f.GetType()))).IsTrue();

        decimal genBudget = (decimal)nextGenState.GetType().GetField("RemainingBudgetUsd")!.GetValue(nextGenState)!;
        await Assert.That(genBudget).IsEqualTo(engRes.NextState.RemainingBudgetUsd);

        return (engRes.NextState, nextGenState);
    }

    private static string GenerateSingleSource(BehaviorTreeDefinition def, string className)
    {
        string json = BehaviorJsonSerializer.Serialize(def);
        string source = $$"""
            using AgentSdk.BehaviorTree;

            namespace Sample;

            [GeneratedBehaviorTree("test.flow.json")]
            public partial class {{className}};
            """;

        GeneratorDriverRunResult result = RunGenerator(source, [new InMemoryAdditionalText("test.flow.json", json)]);
        Diagnostic[] errors = result.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length > 0)
        {
            throw new InvalidOperationException("Generator errors: " + string.Join("; ", errors.Select(static e => $"{e.Id}: {e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}")));
        }

        return result.GeneratedTrees[0].GetText().ToString();
    }

    private static Assembly CompileGeneratedStrictly(BehaviorTreeDefinition def, string className)
    {
        string json = BehaviorJsonSerializer.Serialize(def);
        string source = $$"""
            using AgentSdk.BehaviorTree;

            namespace Sample;

            [GeneratedBehaviorTree("test.flow.json")]
            public partial class {{className}};
            """;

        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references = BuildMetadataReferences();

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: $"GuardCodegen_{className}_{Guid.NewGuid():N}",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                generalDiagnosticOption: ReportDiagnostic.Error));

        btgen::AgentSdk.BehaviorTree.SourceGenerator.BehaviorTreeSourceGenerator generator = new();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            additionalTexts: [new InMemoryAdditionalText("test.flow.json", json)]);

        driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation outputCompilation, out var genDiagnostics);
        Diagnostic[] genErrors = genDiagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (genErrors.Length > 0)
        {
            throw new InvalidOperationException("Generator errors: " + string.Join("; ", genErrors.Select(static e => $"{e.Id}: {e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}")));
        }

        using MemoryStream pe = new();
        var emitResult = outputCompilation.Emit(pe);
        if (!emitResult.Success)
        {
            string details = string.Join(
                Environment.NewLine,
                emitResult.Diagnostics.Select(static d => $"{d.Severity} {d.Id}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)} @ {d.Location.GetLineSpan()}"));
            throw new InvalidOperationException($"Strict emit failed:{Environment.NewLine}{details}");
        }

        pe.Position = 0;
        return AssemblyLoadContext.Default.LoadFromStream(pe);
    }

    [Test]
    public async Task Placement_Codegen_Bitmask_Parallel_And_EngineDelegating_Propagate_Effects()
    {
        NodePlacementSpec agentPlacement = new()
        {
            TargetWorkerId = new WorkerId("worker-gpu-1"),
            StrictTarget = true,
            PlacementTags = ["gpu"],
            RequiredHostCapabilities = ["cuda"],
        };
        NodePlacementSpec gatePlacement = new() { PlacementTags = ["ci"], RequiredHostCapabilities = ["dotnet-10"] };

        await AssertBitmaskPlacementCodegenAsync(agentPlacement, gatePlacement).ConfigureAwait(false);
        await AssertParallelPlacementCodegenAsync(agentPlacement, gatePlacement).ConfigureAwait(false);
        await AssertEngineDelegatingPlacementCodegenAsync(agentPlacement).ConfigureAwait(false);
    }

    private static async Task AssertBitmaskPlacementCodegenAsync(NodePlacementSpec agentPlacement, NodePlacementSpec gatePlacement)
    {
        BehaviorTreeDefinition seqDef = Bt.Tree(
            "placement-seq",
            Bt.Sequence(
                id: "root",
                children:
                [
                    Bt.Agent("coder", id: "code", doneCue: "work.ok", failCue: "work.fail", placement: agentPlacement),
                    Bt.Gate("verify", id: "verify", passCue: "verify.pass", failCue: "verify.fail", placement: gatePlacement),
                ]));

        string seqCode = GenerateSingleSource(seqDef, "PlacementSeqFlow");
        await Assert.That(seqCode).DoesNotContain("BehaviorTreeEngine s_engine = new();", StringComparison.Ordinal);
        await Assert.That(seqCode).Contains("public const string FlowHash = \"", StringComparison.Ordinal);

        Type seqType = CompileGeneratedStrictly(seqDef, "PlacementSeqFlow").GetType("Sample.PlacementSeqFlow")!;
        object seqStartTuple = seqType.GetMethod("StartStruct", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [0m])!;
        object seqState = seqStartTuple.GetType().GetField("Item1")!.GetValue(seqStartTuple)!;
        IReadOnlyList<BehaviorEffect> seqStartFx = (IReadOnlyList<BehaviorEffect>)seqStartTuple.GetType().GetField("Item2")!.GetValue(seqStartTuple)!;
        await Assert.That(seqStartFx.OfType<SpawnAgentEffect>().Single().Placement!.TargetWorkerId).IsEqualTo(new WorkerId("worker-gpu-1"));
        await Assert.That(seqStartFx.OfType<SpawnAgentEffect>().Single().Placement!.StrictTarget).IsTrue();

        MethodInfo seqStep = seqType.GetMethod(
            "StepStruct",
            BindingFlags.Public | BindingFlags.Static,
            [seqType.GetNestedType("GeneratedState")!.MakeByRefType(), typeof(BehaviorInput)])!;
        BehaviorStepResult<BehaviorState> seqStepRes = InvokeStepStructAsGateCheck(seqStep, seqState, new BehaviorInput("work.ok"));
        EvaluateGateEffect seqGate = seqStepRes.Effects.OfType<EvaluateGateEffect>().Single();
        await Assert.That(seqGate.Placement!.PlacementTags).IsEquivalentTo(["ci"]);
        await Assert.That(seqGate.Placement.RequiredHostCapabilities).IsEquivalentTo(["dotnet-10"]);
    }

    private static async Task AssertParallelPlacementCodegenAsync(NodePlacementSpec agentPlacement, NodePlacementSpec gatePlacement)
    {
        BehaviorTreeDefinition parDef = Bt.Tree(
            "placement-par",
            Bt.Parallel(
                join: ParallelJoinMode.All,
                id: "par",
                children:
                [
                    Bt.Agent("coder", id: "code", doneCue: "work.ok", failCue: "work.fail", placement: agentPlacement),
                    Bt.Gate("verify", id: "verify", passCue: "verify.pass", failCue: "verify.fail", placement: gatePlacement),
                ]));

        string parCode = GenerateSingleSource(parDef, "PlacementParFlow");
        await Assert.That(parCode).Contains("ParallelEnterFx_", StringComparison.Ordinal);
        Type parType = CompileGeneratedStrictly(parDef, "PlacementParFlow").GetType("Sample.PlacementParFlow")!;
        object parStartTuple = parType.GetMethod("StartStruct", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [0m])!;
        IReadOnlyList<BehaviorEffect> parStartFx = (IReadOnlyList<BehaviorEffect>)parStartTuple.GetType().GetField("Item2")!.GetValue(parStartTuple)!;
        await Assert.That(parStartFx.OfType<SpawnAgentEffect>().Single().Placement!.TargetWorkerId).IsEqualTo(new WorkerId("worker-gpu-1"));
        await Assert.That(parStartFx.OfType<EvaluateGateEffect>().Single().Placement!.PlacementTags).IsEquivalentTo(["ci"]);
    }

    private static async Task AssertEngineDelegatingPlacementCodegenAsync(NodePlacementSpec agentPlacement)
    {
        BehaviorTreeDefinition fallbackDef = Bt.Tree(
            "placement-fallback",
            Bt.Select(
                id: "root",
                children:
                [
                    Bt.When("FAST", FlowDirective.Complete, guard: "ctx.var('mode') == 'fast'"),
                    Bt.Agent("coder", id: "code", doneCue: "work.ok", failCue: "work.fail", placement: agentPlacement),
                ]));

        string fbCode = GenerateSingleSource(fallbackDef, "PlacementFallbackFlow");
        await Assert.That(fbCode).Contains("BehaviorTreeEngine s_engine = new();", StringComparison.Ordinal);
        Type fbType = CompileGeneratedStrictly(fallbackDef, "PlacementFallbackFlow").GetType("Sample.PlacementFallbackFlow")!;
        object fbInstance = Activator.CreateInstance(fbType)!;
        Type reducerInterface = typeof(IRunReducer<,>).MakeGenericType(fbType.GetNestedType("GeneratedState")!, typeof(BehaviorInput));
        object fbStartTuple = reducerInterface.GetMethod("Start")!.Invoke(fbInstance, [0m, null])!;
        IReadOnlyList<BehaviorEffect> fbStartFx = (IReadOnlyList<BehaviorEffect>)fbStartTuple.GetType().GetField("Item2")!.GetValue(fbStartTuple)!;
        SpawnAgentEffect fbSpawn = fbStartFx.OfType<SpawnAgentEffect>().Single();
        await Assert.That(fbSpawn.Placement!.TargetWorkerId).IsEqualTo(new WorkerId("worker-gpu-1"));
        await Assert.That(fbSpawn.Placement.StrictTarget).IsTrue();
    }

    private static BehaviorStepResult<BehaviorState> InvokeStepStructAsGateCheck(
        MethodInfo stepMethod,
        object genState,
        BehaviorInput input)
    {
        object[] args = [genState, input];
        object rawResult = stepMethod.Invoke(null, args)!;
        IReadOnlyList<BehaviorEffect> effects = (IReadOnlyList<BehaviorEffect>)rawResult.GetType().GetProperty("Effects")!.GetValue(rawResult)!;
        return new BehaviorStepResult<BehaviorState>(new BehaviorState(), effects, [], 0);
    }

    private static GeneratorDriverRunResult RunGenerator(
        string sourceCode,
        IReadOnlyList<AdditionalText>? additionalTexts = null)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(sourceCode);
        MetadataReference[] references = BuildMetadataReferences();

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "BehaviorTreeGuardCodegenTestAssembly",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        btgen::AgentSdk.BehaviorTree.SourceGenerator.BehaviorTreeSourceGenerator generator = new();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            additionalTexts: additionalTexts ?? []);

        driver = driver.RunGenerators(compilation);
        return driver.GetRunResult();
    }

    private static MetadataReference[] BuildMetadataReferences()
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<MetadataReference> refs = [];

        AddAssembly(typeof(object).Assembly, seen, refs);
        AddAssembly(typeof(BehaviorTreeDefinition).Assembly, seen, refs);
        AddAssembly(typeof(WorkerId).Assembly, seen, refs);
        AddAssembly(typeof(Enumerable).Assembly, seen, refs);

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (string path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.Equals(
                    Path.GetFileName(path),
                    "AgentSdk.BehaviorTree.SourceGenerator.dll",
                    StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seen.Add(path) && File.Exists(path))
                {
                    refs.Add(MetadataReference.CreateFromFile(path));
                }
            }
        }

        return [.. refs];
    }

    private static void AddAssembly(Assembly assembly, HashSet<string> seen, List<MetadataReference> refs)
    {
        if (!string.IsNullOrEmpty(assembly.Location) && seen.Add(assembly.Location))
        {
            refs.Add(MetadataReference.CreateFromFile(assembly.Location));
        }
    }

    private sealed class InMemoryAdditionalText(string path, string content) : AdditionalText
    {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) =>
            SourceText.From(content, Encoding.UTF8);
    }
}
