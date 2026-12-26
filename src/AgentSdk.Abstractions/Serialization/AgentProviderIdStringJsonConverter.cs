using System.Text.Json;
using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Serialization;

/// <summary>
/// Opt-in AOT-safe JSON converter that serializes <see cref="AgentProviderId"/> as a bare JSON string
/// rather than the default <c>{"value":"..."}</c> object representation used by <see cref="AgentSdkJsonContext"/>.
/// </summary>
public sealed class AgentProviderIdStringJsonConverter : JsonConverter<AgentProviderId>
{
    /// <inheritdoc />
    public override AgentProviderId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? value = reader.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new JsonException("AgentProviderId value cannot be null or empty.");
        }

        return new AgentProviderId(value);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, AgentProviderId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Value);
    }

    /// <inheritdoc />
    public override AgentProviderId ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? value = reader.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new JsonException("AgentProviderId property name cannot be null or empty.");
        }

        return new AgentProviderId(value);
    }

    /// <inheritdoc />
    public override void WriteAsPropertyName(Utf8JsonWriter writer, AgentProviderId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WritePropertyName(value.Value);
    }
}
