using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Serialization;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// Factory creating the default NativeAOT-safe wire serializer for <c>AgentSdk.Nats</c>.
/// </summary>
public static class NatsSerializerFactory
{
    private static readonly SystemTextJsonAgentSerializer InnerSerializer = CreateInnerSerializer();
    private static readonly NatsLenientAgentEventSerializer DefaultSerializer = new(InnerSerializer);

    /// <summary>
    /// Creates an AOT-safe serializer backed by <see cref="NatsJsonContext"/> combined with
    /// <see cref="AgentSdkJsonContext.Default"/> and lenient <see cref="AgentEvent"/> discriminator decoding.
    /// </summary>
    /// <returns>The default AOT-safe serializer.</returns>
    public static IAgentSerializer CreateDefault() => DefaultSerializer;

    /// <summary>
    /// Decodes an <see cref="AgentEvent"/> JSON payload leniently, converting unrecognized polymorphic
    /// <c>$type</c> discriminators into <see cref="UnknownAgentEvent"/> instead of throwing <see cref="JsonException"/>.
    /// </summary>
    /// <param name="payload">UTF-8 JSON payload bytes.</param>
    /// <param name="serializer">Optional inner serializer; defaults to the base JSON serializer.</param>
    /// <returns>The decoded <see cref="AgentEvent"/> or <see cref="UnknownAgentEvent"/>.</returns>
    public static AgentEvent DeserializeAgentEventLenient(
        ReadOnlySpan<byte> payload,
        IAgentSerializer? serializer = null) =>
        NatsLenientAgentEventSerializer.DeserializeAgentEventLenient(payload, serializer ?? InnerSerializer);

    private static SystemTextJsonAgentSerializer CreateInnerSerializer()
    {
        JsonSerializerOptions rootOptions = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            TypeInfoResolver = JsonTypeInfoResolver.Combine(NatsJsonContext.Default, AgentSdkJsonContext.Default),
            Converters =
            {
                new AgentProviderIdStringJsonConverter(),
                new ReadOnlySetStringJsonConverter(),
                new NatsReadOnlySetAccountIdJsonConverter(),
            },
        };
        return new SystemTextJsonAgentSerializer(rootOptions);
    }
}
