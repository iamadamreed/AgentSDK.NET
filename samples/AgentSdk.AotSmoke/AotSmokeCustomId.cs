using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.AotSmoke;

[StronglyTypedId]
[JsonConverter(typeof(StronglyTypedIdJsonConverter<AotSmokeCustomId>))]
internal readonly partial record struct AotSmokeCustomId(string Value);
