namespace AgentSdk.Abstractions.Identifiers;

/// <summary>
/// Marks a <c>partial readonly record struct</c> with a <c>string Value</c> property for
/// source-generated <see cref="ISpanParsable{TSelf}"/>, <see cref="ISpanFormattable"/>,
/// <see cref="IUtf8SpanFormattable"/>, and bare-string <c>System.Text.Json</c> converter support.
/// </summary>
[AttributeUsage(AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class StronglyTypedIdAttribute : Attribute
{
    /// <summary>
    /// Gets or sets a value indicating whether parsed values are validated using the
    /// standard ASCII identifier rules (length 1..64, <c>[A-Za-z0-9_-]</c>).
    /// When <see langword="false"/>, any non-null, non-whitespace string is accepted.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool ValidateIdentifier { get; init; } = true;
}
