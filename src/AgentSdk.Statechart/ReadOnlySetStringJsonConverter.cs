using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSdk.Statechart;

/// <summary>
/// AOT-safe JSON converter supporting <see cref="IReadOnlySet{T}"/> of strings on both .NET 10 and .NET 11.
/// </summary>
internal sealed class ReadOnlySetStringJsonConverter : JsonConverter<IReadOnlySet<string>>
{
    public override IReadOnlySet<string> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected a JSON array when deserializing a string set.");
        }

        HashSet<string> result = new(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return result;
            }

            if (reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException("Expected string element in string set array.");
            }

            string? item = reader.GetString();
            if (item is not null)
            {
                result.Add(item);
            }
        }

        throw new JsonException("Unterminated JSON array while deserializing string set.");
    }

    public override void Write(
        Utf8JsonWriter writer,
        IReadOnlySet<string> value,
        JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (string item in value.OrderBy(static s => s, StringComparer.Ordinal))
        {
            writer.WriteStringValue(item);
        }

        writer.WriteEndArray();
    }
}
