using System.Text.Json.Serialization;

namespace AgentSdk.AotSmoke;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AotSmokeCustomId))]
[JsonSerializable(typeof(Dictionary<AotSmokeCustomId, string>))]
internal sealed partial class AotSmokeJsonContext : JsonSerializerContext;
