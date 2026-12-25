using System.Text.Json.Serialization;

namespace AgentSdk.StageGates;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ReviewVerdict))]
[JsonSerializable(typeof(GateFinding))]
[JsonSerializable(typeof(IReadOnlyList<GateFinding>))]
[JsonSerializable(typeof(GoTestJsonEvent))]
internal sealed partial class StageGatesJsonContext : JsonSerializerContext;
