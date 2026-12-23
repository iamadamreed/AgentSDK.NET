namespace AgentSdk.Abstractions.Identifiers;

/// <summary>
/// Strongly-typed identifier for a distributed worker node.
/// </summary>
/// <param name="Value">The raw validated identifier value.</param>
public readonly record struct WorkerId(string Value)
{
    /// <summary>
    /// Gets the validated identifier value.
    /// </summary>
    public string Value { get; } = IdentifierGuard.Validate(Value, nameof(Value));

    /// <inheritdoc />
    public override string ToString() => Value;
}
