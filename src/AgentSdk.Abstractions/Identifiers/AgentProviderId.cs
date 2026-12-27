using System.Text;
using System.Text.Json.Serialization;

namespace AgentSdk.Abstractions.Identifiers;

/// <summary>
/// Strongly-typed identifier for a coding-agent harness provider.
/// </summary>
/// <param name="Value">The raw validated identifier value.</param>
[StronglyTypedId]
[JsonConverter(typeof(StronglyTypedIdJsonConverter<AgentProviderId>))]
public readonly partial record struct AgentProviderId(string Value)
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

    /// <summary>
    /// Attempts to parse an <see cref="AgentProviderId"/> directly from UTF-8 bytes,
    /// returning cached static singletons for built-in providers with zero allocations.
    /// </summary>
    /// <param name="utf8">The UTF-8 byte sequence to parse.</param>
    /// <param name="result">When this method returns <see langword="true"/>, contains the parsed identifier.</param>
    /// <returns><see langword="true"/> if <paramref name="utf8"/> is valid; otherwise <see langword="false"/>.</returns>
    public static bool TryParseUtf8(ReadOnlySpan<byte> utf8, out AgentProviderId result)
    {
        if (utf8.SequenceEqual("claude"u8))
        {
            result = Claude;
            return true;
        }

        if (utf8.SequenceEqual("antigravity"u8))
        {
            result = Antigravity;
            return true;
        }

        if (utf8.SequenceEqual("grok"u8))
        {
            result = Grok;
            return true;
        }

        if (!IdentifierGuard.IsValidUtf8(utf8))
        {
            result = default;
            return false;
        }

        result = new AgentProviderId(Encoding.ASCII.GetString(utf8));
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => Value;
}
