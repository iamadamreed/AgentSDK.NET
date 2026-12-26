using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSdk.Abstractions.Serialization;

/// <summary>
/// Opt-in AOT-safe JSON converter for <see cref="IReadOnlySet{T}"/> of strings that deduplicates using
/// <see cref="StringComparer.Ordinal"/> and writes entries in deterministic ordinal order.
/// </summary>
public sealed class ReadOnlySetStringJsonConverter : JsonConverter<IReadOnlySet<string>>
{
    /// <inheritdoc />
    public override IReadOnlySet<string> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return FrozenSet<string>.Empty;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"Expected array token for IReadOnlySet<string>, got {reader.TokenType}.");
        }

        HashSet<string> set = new(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return set;
            }

            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException($"Expected string element in IReadOnlySet<string> array, got {reader.TokenType}.");
            }

            string? item = reader.GetString();
            if (item is not null)
            {
                set.Add(item);
            }
        }

        throw new JsonException("Unterminated JSON array while deserializing IReadOnlySet<string>.");
    }

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer,
        IReadOnlySet<string> value,
        JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);

        writer.WriteStartArray();
        if (value.Count > 1)
        {
            foreach (string item in value.OrderBy(static s => s, StringComparer.Ordinal))
            {
                writer.WriteStringValue(item);
            }
        }
        else
        {
            foreach (string item in value)
            {
                writer.WriteStringValue(item);
            }
        }

        writer.WriteEndArray();
    }
}
