extern alias btgen;

using System.Reflection;
using System.Text;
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
