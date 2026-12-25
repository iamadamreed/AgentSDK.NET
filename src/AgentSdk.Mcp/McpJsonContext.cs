using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(McpToolDefinition))]
[JsonSerializable(typeof(IReadOnlyList<McpToolDefinition>))]
[JsonSerializable(typeof(McpToolCallResult))]
[JsonSerializable(typeof(CollaborationMessageResult))]
[JsonSerializable(typeof(BroadcastStatusResult))]
[JsonSerializable(typeof(McpStatusSnapshot))]
[JsonSerializable(typeof(InboxMessageItem))]
[JsonSerializable(typeof(IReadOnlyList<InboxMessageItem>))]
[JsonSerializable(typeof(SpawnSubagentRequest))]
[JsonSerializable(typeof(SpawnSubagentResult))]
[JsonSerializable(typeof(ForkSubagentResult))]
[JsonSerializable(typeof(ParallelTaskSpec))]
[JsonSerializable(typeof(IReadOnlyList<ParallelTaskSpec>))]
[JsonSerializable(typeof(ParallelSpawnResult))]
[JsonSerializable(typeof(HumanQuestionOption))]
[JsonSerializable(typeof(IReadOnlyList<HumanQuestionOption>))]
[JsonSerializable(typeof(HumanGateYieldResult))]
[JsonSerializable(typeof(StatechartDecisionResult))]
internal sealed partial class McpJsonContext : JsonSerializerContext;
