using System.Text.Json.Serialization;
using AgentSdk.Mcp;

namespace AgentSdk.Benchmarks;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BroadcastStatusResult))]
[JsonSerializable(typeof(BehaviorDecisionResult))]
internal sealed partial class McpBenchJsonContext : JsonSerializerContext;
