using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSdk.Abstractions.Identifiers;

/// <summary>
/// AOT-safe, zero-reflection <see cref="JsonConverter{T}"/> that reads and writes any
/// <see cref="IStronglyTypedId{TSelf}"/> as a bare JSON string and dictionary property name.
/// Apply <c>[JsonConverter(typeof(StronglyTypedIdJsonConverter&lt;MyId&gt;))]</c> directly on a
/// <see cref="StronglyTypedIdAttribute"/> struct when a <see cref="JsonSerializerContext"/> in the
/// same compilation serializes it so <c>System.Text.Json</c>'s source generator observes the converter
/// during parallel source generation.
/// </summary>
/// <typeparam name="TId">The concrete strongly-typed identifier struct.</typeparam>
public sealed class StronglyTypedIdJsonConverter<TId> : JsonConverter<TId>
    where TId : struct, IStronglyTypedId<TId>
{
    private const int MaxStackUnescapeBytes = 384;

    /// <inheritdoc />
    public override TId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Expected string token for {typeof(TId).Name}, got {reader.TokenType}.");
        }

        if (TryReadFast(ref reader, out TId parsed))
        {
            return parsed;
        }

        throw new JsonException($"Invalid {typeof(TId).Name} value.");
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, TId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Value);
    }

    /// <inheritdoc />
    public override TId ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (TryReadFast(ref reader, out TId parsed))
        {
            return parsed;
        }

        throw new JsonException($"Invalid {typeof(TId).Name} property name.");
    }

    /// <inheritdoc />
    public override void WriteAsPropertyName(Utf8JsonWriter writer, TId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WritePropertyName(value.Value ?? string.Empty);
    }

    private static bool TryReadFast(ref Utf8JsonReader reader, out TId parsed)
    {
        if (!reader.HasValueSequence && !reader.ValueIsEscaped)
        {
            return TId.TryParseUtf8(reader.ValueSpan, out parsed);
        }

        long rawLength = reader.HasValueSequence ? reader.ValueSequence.Length : reader.ValueSpan.Length;
        if (rawLength <= MaxStackUnescapeBytes)
        {
            Span<byte> stackBuf = stackalloc byte[MaxStackUnescapeBytes];
            int written = reader.CopyString(stackBuf);
            return TId.TryParseUtf8(stackBuf[..written], out parsed);
        }

        string? raw = reader.GetString();
        return TId.TryParse(raw, CultureInfo.InvariantCulture, out parsed);
    }
}
