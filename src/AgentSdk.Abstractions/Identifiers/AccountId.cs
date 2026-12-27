using System.Text.Json.Serialization;

namespace AgentSdk.Abstractions.Identifiers;

/// <summary>
/// Strongly-typed identifier for a provider credential account slot.
/// </summary>
/// <param name="Value">The raw validated identifier value.</param>
[StronglyTypedId]
[JsonConverter(typeof(StronglyTypedIdJsonConverter<AccountId>))]
public readonly partial record struct AccountId(string Value)
{
    /// <summary>
    /// Gets the validated identifier value.
    /// </summary>
    public string Value { get; } = IdentifierGuard.Validate(Value, nameof(Value));

    /// <inheritdoc />
    public override string ToString() => Value;
}
