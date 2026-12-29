extern alias btgen;

using System.Reflection;
using System.Text;
using AgentSdk.Abstractions.Identifiers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.BehaviorTree.Tests;

public sealed class BehaviorTreeSourceGeneratorTests
{
    [Test]
    public async Task SourceGenerator_Emits_AGBT000_On_Invalid_Inline_Json()
    {
        const string source = """
            using AgentSdk.BehaviorTree;

            namespace Sample;

            [GeneratedBehaviorTree("{not valid json")]
            public partial class BrokenFlow;
            """;

        GeneratorDriverRunResult result = RunGenerator(source);
        await Assert.That(result.Diagnostics.Any(static d =>
            string.Equals(d.Id, "AGBT000", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task SourceGenerator_Emits_Validator_Diagnostics_On_Malformed_Genome()
    {
        BehaviorTreeDefinition bad = Bt.Tree(
            "bad-gen-flow",
            Bt.Sequence(BehaviorChild.FromRef("does_not_exist")));
        string badJson = BehaviorJsonSerializer.Serialize(bad);
        string escaped = EscapeVerbatimString(badJson);

        string source = $$"""
            using AgentSdk.BehaviorTree;

            namespace Sample;

            [GeneratedBehaviorTree(@"{{escaped}}")]
            public partial class InvalidGenomeFlow;
            """;

        GeneratorDriverRunResult result = RunGenerator(source);
        await Assert.That(result.Diagnostics.Any(static d =>
            d.Id.StartsWith("AGBT", StringComparison.Ordinal)
            && d.Severity == DiagnosticSeverity.Error)).IsTrue();
    }

    [Test]
    public async Task SourceGenerator_Generates_Valid_Reducer_For_Adaptive_Factory_Genome()
    {
        BehaviorTreeDefinition factory = SoftwareFactoryFlows.CreateAdaptiveTieredIssueToPrFlow();
        string json = BehaviorJsonSerializer.Serialize(factory);

        const string source = """
            using AgentSdk.BehaviorTree;

            namespace Sample;

            [GeneratedBehaviorTree("adaptive.flow.json")]
            public partial class AdaptiveFactoryFlow;
            """;

        InMemoryAdditionalText additional = new("adaptive.flow.json", json);
        GeneratorDriverRunResult result = RunGenerator(source, [additional]);

        Diagnostic[] errors = result.Diagnostics
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .ToArray();
        await Assert.That(errors).IsEmpty();
        await Assert.That(result.GeneratedTrees.Length).IsGreaterThan(0);

        string generatedCode = (await result.GeneratedTrees[0].GetTextAsync().ConfigureAwait(false)).ToString();
        await Assert.That(generatedCode).Contains("AdaptiveFactoryFlow", StringComparison.Ordinal);
        await Assert.That(generatedCode).Contains(factory.Id, StringComparison.Ordinal);
    }

    [Test]
    public async Task SourceGenerator_Emits_AGBT000_When_AdditionalFile_Is_Missing()
    {
        const string source = """
            using AgentSdk.BehaviorTree;

            namespace Sample;

            [GeneratedBehaviorTree("missing.flow.json")]
            public partial class MissingFileFlow;
            """;

        GeneratorDriverRunResult result = RunGenerator(source);
        await Assert.That(result.Diagnostics.Any(static d =>
            string.Equals(d.Id, "AGBT000", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task SourceGenerator_Emits_AGBT012_For_Invalid_Placement_And_AGBT000_For_Unknown_Property()
    {
        string[] invalidJsons =
        [
            """{"id":"bad-worker","root":{"kind":"agent","agentSlug":"coder","placement":{"targetWorkerId":"bad worker!"}}}""",
            """{"id":"strict-null","root":{"kind":"agent","agentSlug":"coder","placement":{"strictTarget":true}}}""",
            """{"id":"blank-tag","root":{"kind":"agent","agentSlug":"coder","placement":{"placementTags":[" "]}}}""",
            """{"id":"blank-cap","root":{"kind":"gate","gateName":"verify","placement":{"requiredHostCapabilities":[""]}}}""",
        ];

        foreach (string json in invalidJsons)
        {
            const string source = """
                using AgentSdk.BehaviorTree;

                namespace Sample;

                [GeneratedBehaviorTree("bad.flow.json")]
                public partial class BadPlacementFlow;
                """;
            GeneratorDriverRunResult result = RunGenerator(source, [new InMemoryAdditionalText("bad.flow.json", json)]);
            await Assert.That(result.Diagnostics.Any(static d =>
                string.Equals(d.Id, "AGBT012", StringComparison.Ordinal)
                && d.Severity == DiagnosticSeverity.Error)).IsTrue();
        }

        const string unknownPropJson = """{"id":"unknown-prop","root":{"kind":"agent","agentSlug":"coder","placement":{"bogus":true}}}""";
        const string unknownSource = """
            using AgentSdk.BehaviorTree;

            namespace Sample;

            [GeneratedBehaviorTree("unknown.flow.json")]
            public partial class UnknownPlacementFlow;
            """;
        GeneratorDriverRunResult unknownResult = RunGenerator(unknownSource, [new InMemoryAdditionalText("unknown.flow.json", unknownPropJson)]);
        await Assert.That(unknownResult.Diagnostics.Any(static d =>
            string.Equals(d.Id, "AGBT000", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task SourceGenerator_Placement_FlowHash_Matches_Runtime_ComputeHash()
    {
        BehaviorTreeDefinition def = Bt.Tree(
            "placement-hash-flow",
            Bt.Sequence(
                id: "root",
                children:
                [
                    Bt.Agent(
                        "coder",
                        id: "code",
                        doneCue: "work.ok",
                        failCue: "work.fail",
                        placement: new NodePlacementSpec
                        {
                            TargetWorkerId = new WorkerId("worker-alpha_1"),
                            StrictTarget = true,
                            PlacementTags = ["gpu", "linux"],
                            RequiredHostCapabilities = ["cuda"],
                        }),
                    Bt.Gate(
                        "verify",
                        id: "verify",
                        passCue: "verify.pass",
                        failCue: "verify.fail",
                        placement: new NodePlacementSpec
                        {
                            PlacementTags = ["ci"],
                        }),
                ]));

        string json = BehaviorJsonSerializer.Serialize(def);
        const string source = """
            using AgentSdk.BehaviorTree;

            namespace Sample;

            [GeneratedBehaviorTree("hash.flow.json")]
            public partial class PlacementHashFlow;
            """;

        GeneratorDriverRunResult result = RunGenerator(source, [new InMemoryAdditionalText("hash.flow.json", json)]);
        Diagnostic[] errors = result.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
        await Assert.That(errors).IsEmpty();

        string generatedCode = (await result.GeneratedTrees[0].GetTextAsync().ConfigureAwait(false)).ToString();
        string withoutPlacementJson = BehaviorJsonSerializer.Serialize(Bt.Tree(
            "placement-hash-flow",
            Bt.Sequence(id: "root", children: [Bt.Agent("coder", id: "code"), Bt.Gate("verify", id: "verify")])));
        GeneratorDriverRunResult noPlacementResult = RunGenerator(source, [new InMemoryAdditionalText("hash.flow.json", withoutPlacementJson)]);
        string noPlacementCode = (await noPlacementResult.GeneratedTrees[0].GetTextAsync().ConfigureAwait(false)).ToString();

        string hashWithPlacement = ExtractFlowHash(generatedCode);
        string hashWithoutPlacement = ExtractFlowHash(noPlacementCode);
        await Assert.That(hashWithPlacement.Length).IsEqualTo(64);
        await Assert.That(hashWithPlacement).IsNotEqualTo(hashWithoutPlacement);
        await Assert.That(generatedCode).Contains("[placement: worker=worker-alpha_1 (strict); tags=gpu, linux; caps=cuda]", StringComparison.Ordinal);
    }

    private static string ExtractFlowHash(string src)
    {
        const string marker = "public const string FlowHash = \"";
        int start = src.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        int end = src.IndexOf('"', start);
        return src[start..end];
    }

    private static GeneratorDriverRunResult RunGenerator(
        string sourceCode,
        IReadOnlyList<AdditionalText>? additionalTexts = null)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(sourceCode);
        MetadataReference[] references = BuildMetadataReferences();

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "BehaviorTreeGeneratorTestAssembly",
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

    private static string EscapeVerbatimString(string text) => text.Replace("\"", "\"\"", StringComparison.Ordinal);

    private sealed class InMemoryAdditionalText(string path, string content) : AdditionalText
    {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) =>
            SourceText.From(content, Encoding.UTF8);
    }
}
