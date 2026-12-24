using System.Text.Json.Serialization;

namespace AgentSdk.Abstractions.Identifiers;

/// <summary>
/// Strongly-typed identifier for a coding-agent harness provider.
/// </summary>
/// <param name="Value">The raw validated identifier value.</param>
[method: JsonConstructor]
public readonly record struct AgentProviderId(string Value)
{
    /// <summary>
    /// The Claude Code harness provider identifier (<c>"claude"</c>).
    /// </summary>
    public static readonly AgentProviderId Claude = new("claude");

    /// <summary>
    /// The Antigravity harness provider identifier (<c>"antigravity"</c>).
    /// </summary>
    public static readonly AgentProviderId Antigravity = new("antigravity");

    /// <summary>
    /// The Grok Build harness provider identifier (<c>"grok"</c>).
    /// </summary>
    public static readonly AgentProviderId Grok = new("grok");

    /// <summary>
    /// Gets the validated identifier value.
    /// </summary>
    public string Value { get; } = IdentifierGuard.Validate(Value, nameof(Value));

    /// <inheritdoc />
    public override string ToString() => Value;
}
