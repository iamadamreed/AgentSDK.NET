using System.Text.Json;
using AgentSdk.Mcp;
using BenchmarkDotNet.Attributes;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class McpDispatchBenchmarks
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    private static readonly byte[] ToolCallPayload =
        """{"jsonrpc":"2.0","params":{"name":"echo_count","arguments":{"count":3,"text":"hello"}},"id":42,"method":"tools/call"}"""u8.ToArray();

    private BroadcastStatusResult _statusResult = null!;
    private BehaviorDecisionResult _decisionResult = null!;

    [GlobalSetup]
    public void Setup()
    {
        _statusResult = new BroadcastStatusResult("running", BaseTime);
        _decisionResult = new BehaviorDecisionResult(
            Accepted: false,
            NextSummary: null,
            GuardError: "budget.remaining_usd >= 1.0 failed",
            LegalCues: ["plan.approve", "plan.reject"],
            BlueprintExcerpt: "await Approve plan");
    }

    [Benchmark(Baseline = true)]
    public string ParseRequestJsonDocument()
    {
        using JsonDocument doc = JsonDocument.Parse(ToolCallPayload);
        JsonElement root = doc.RootElement;
        return root.TryGetProperty("method"u8, out JsonElement methodProp)
            ? methodProp.GetString() ?? string.Empty
            : string.Empty;
    }

    [Benchmark]
    public string ParseRequestHeaderScanner()
    {
        ParsedMcpRpcRequest parsed = McpJsonRpcHeaderScanner.ParseRequest(ToolCallPayload);
        return parsed.Method ?? string.Empty;
    }

    [Benchmark]
    public string CanonicalizeStatusTwoPass()
    {
        string raw = JsonSerializer.Serialize(_statusResult, McpBenchJsonContext.Default.BroadcastStatusResult);
        return DeterministicSchemaWriter.CanonicalizeJson(raw);
    }

    [Benchmark]
    public string SerializeStatusSinglePass() =>
        JsonSerializer.Serialize(_statusResult, McpBenchJsonContext.Default.BroadcastStatusResult);

    [Benchmark]
    public string CanonicalizeDecisionTwoPass()
    {
        string raw = JsonSerializer.Serialize(_decisionResult, McpBenchJsonContext.Default.BehaviorDecisionResult);
        return DeterministicSchemaWriter.CanonicalizeJson(raw);
    }

    [Benchmark]
    public string SerializeDecisionSinglePass() =>
        JsonSerializer.Serialize(_decisionResult, McpBenchJsonContext.Default.BehaviorDecisionResult);
}
