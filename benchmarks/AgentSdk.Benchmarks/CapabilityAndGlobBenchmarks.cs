using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Importers;
using AgentSdk.Capabilities.Tools;
using BenchmarkDotNet.Attributes;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class CapabilityAndGlobBenchmarks
{
    private const string SampleAgentMarkdown = """
        ---
        name: bench-agent
        description: "Benchmark agent package"
        skills: "alpha,beta"
        tools:
          - file_read
          - file_search
        ---
        You are a concise engineering assistant.
        """;

    private string _matchedPath = string.Empty;
    private string _unmatchedPath = string.Empty;
    private string _pattern = string.Empty;
    private string _version = string.Empty;
    private string _range = string.Empty;

    [GlobalSetup]
    public void Setup()
    {
        _matchedPath = "src/AgentSdk.Session/Runtime/SessionFold.cs";
        _unmatchedPath = ".git/objects/ab/cdef0123456789";
        _pattern = "src/**/*.cs";
        _version = "10.0.100";
        _range = "^10.0.0 || ^11.0.0";
    }

    [Benchmark(Baseline = true)]
    public bool GlobMatchHit() => PathGlobMatcher.IsMatch(_matchedPath, _pattern);

    [Benchmark]
    public bool GlobMatchMiss() => PathGlobMatcher.IsMatch(_unmatchedPath, _pattern);

    [Benchmark]
    public bool SemVerMatch() => SemVerRangeMatcher.IsMatch(_version, _range);

    [Benchmark]
    public AgentPackage ImportClaudeMarkdown() => ClaudeMarkdownImporter.ImportAgentMarkdown(SampleAgentMarkdown, "bench-agent");
}
