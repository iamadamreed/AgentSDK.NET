using AgentSdk.Session.Storage;
using AgentSdk.StageGates;
using BenchmarkDotNet.Attributes;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class StageGateBenchmarks
{
    private const string Schema = """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "$defs": { "tag": { "type": "string", "pattern": "^[a-z]+$" } },
          "type": "object",
          "additionalProperties": false,
          "required": ["name"],
          "properties": { "name": { "$ref": "#/$defs/tag" } }
        }
        """;

    private DiffRatchetStageGate _diffGate = null!;
    private StageGateContext _cleanDiffContext = null!;
    private StageGateContext _blockedDiffContext = null!;
    private ArtifactSchemaStageGate _schemaGate = null!;
    private StageGateContext _schemaContext = null!;

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _diffGate = new DiffRatchetStageGate(protectedPaths: ["Directory.Build.props", ".github/**"]);
        _cleanDiffContext = new StageGateContext
        {
            WorkingDirectory = "workspace",
            ChangedPaths = ["src/Feature.cs", "tests/FeatureTests.cs"],
            CandidateDiffText = "+public sealed class Feature {}\n+// clean diff\n",
        };
        _blockedDiffContext = new StageGateContext
        {
            WorkingDirectory = "workspace",
            ChangedPaths = ["Directory.Build.props", "src/Feature.cs"],
            CandidateDiffText = "+<NoWarn>CS1591</NoWarn>\n",
        };

        InMemoryArtifactStore store = new();
        await store.WriteAsync("bench", "ok.json", "application/json", """{"name":"valid"}""").ConfigureAwait(false);

        _schemaGate = new ArtifactSchemaStageGate("schema-bench", [new ArtifactSchemaRule { ArtifactName = "ok.json", JsonSchema = Schema }]);
        _schemaContext = new StageGateContext
        {
            WorkingDirectory = "workspace",
            ArtifactStore = store,
            ArtifactScope = "bench",
        };
    }

    [Benchmark(Baseline = true)]
    public Task<GateVerdict> DiffRatchetCleanAsync() => _diffGate.EvaluateAsync(_cleanDiffContext);

    [Benchmark]
    public Task<GateVerdict> DiffRatchetProtectedPathViolationAsync() => _diffGate.EvaluateAsync(_blockedDiffContext);

    [Benchmark]
    public Task<GateVerdict> ArtifactSchemaValidAsync() => _schemaGate.EvaluateAsync(_schemaContext);
}
