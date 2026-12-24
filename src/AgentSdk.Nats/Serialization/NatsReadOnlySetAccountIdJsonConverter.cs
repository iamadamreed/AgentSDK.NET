using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Nats.Serialization;

internal sealed class NatsReadOnlySetAccountIdJsonConverter : JsonConverter<IReadOnlySet<AccountId>>
{
    public override IReadOnlySet<AccountId> Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return FrozenSet<AccountId>.Empty;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"Expected array token for IReadOnlySet<AccountId>, got {reader.TokenType}.");
        }

        HashSet<AccountId> set = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            string? item = reader.GetString();
            if (!string.IsNullOrWhiteSpace(item))
            {
                set.Add(new AccountId(item));
            }
        }

        return set;
    }

    public override void Write(
        Utf8JsonWriter writer,
        IReadOnlySet<AccountId> value,
        JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (AccountId item in value.OrderBy(static id => id.Value, StringComparer.Ordinal))
        {
            writer.WriteStringValue(item.Value);
        }

        writer.WriteEndArray();
    }
}
