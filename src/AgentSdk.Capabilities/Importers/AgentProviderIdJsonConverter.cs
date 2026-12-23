using System.Text.Json;
using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Capabilities.Importers;

internal sealed class AgentProviderIdJsonConverter : JsonConverter<AgentProviderId>
{
    public override AgentProviderId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? value = reader.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new JsonException("AgentProviderId value cannot be null or empty.");
        }

        return new AgentProviderId(value);
    }

    public override void Write(Utf8JsonWriter writer, AgentProviderId value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.Value);

    public override AgentProviderId ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? value = reader.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new JsonException("AgentProviderId property name cannot be null or empty.");
        }

        return new AgentProviderId(value);
    }

    public override void WriteAsPropertyName(Utf8JsonWriter writer, AgentProviderId value, JsonSerializerOptions options)
        => writer.WritePropertyName(value.Value);
}
