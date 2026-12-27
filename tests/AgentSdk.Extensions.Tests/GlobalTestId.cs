#pragma warning disable MA0047 // Intentionally tests global-namespace [StronglyTypedId] generation.
using AgentSdk.Abstractions.Identifiers;

[StronglyTypedId]
internal readonly partial record struct GlobalTestId(string Value);
