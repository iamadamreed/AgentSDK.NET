using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Extensions.Tests;

internal sealed partial class NestedIdContainer
{
    [StronglyTypedId]
    internal readonly partial record struct NestedCustomId(string Value);
}
