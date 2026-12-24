using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentSdk.Nats.Serialization;

internal sealed class NatsReadOnlySetStringJsonConverter : JsonConverter<IReadOnlySet<string>>
{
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
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            string? item = reader.GetString();
            if (item is not null)
            {
                set.Add(item);
            }
        }

        return set;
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
