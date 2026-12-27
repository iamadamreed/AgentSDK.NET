using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Extensions.Tests;

[StronglyTypedId(ValidateIdentifier = false)]
internal readonly partial record struct FreeformCustomId(string Value);
