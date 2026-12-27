using System.Text.Json.Serialization;

namespace AgentSdk.Abstractions.Identifiers;

/// <summary>
/// Strongly-typed identifier for an agent session.
/// </summary>
/// <param name="Value">The raw validated identifier value.</param>
[StronglyTypedId]
[JsonConverter(typeof(StronglyTypedIdJsonConverter<SessionId>))]
public readonly partial record struct SessionId(string Value)
{
    /// <summary>
    /// Gets the validated identifier value.
    /// </summary>
    public string Value { get; } = IdentifierGuard.Validate(Value, nameof(Value));

    /// <inheritdoc />
    public override string ToString() => Value;
}
