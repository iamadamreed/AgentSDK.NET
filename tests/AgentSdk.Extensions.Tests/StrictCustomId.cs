using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Extensions.Tests;

[StronglyTypedId]
internal readonly partial record struct StrictCustomId(string Value);
