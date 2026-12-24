using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AgentSdk.Abstractions.Serialization;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// Factory creating the default NativeAOT-safe wire serializer for <c>AgentSdk.Nats</c>.
/// </summary>
public static class NatsSerializerFactory
{
    /// <summary>
    /// Creates a <see cref="SystemTextJsonAgentSerializer"/> backed by <see cref="NatsJsonContext"/>
    /// combined with <see cref="AgentSdkJsonContext.Default"/>.
    /// </summary>
    /// <returns>The default AOT-safe serializer.</returns>
    public static IAgentSerializer CreateDefault()
    {
        JsonSerializerOptions converterOptions = CreateBaseOptions();
        NatsJsonContext natsContext = new(converterOptions);

        JsonSerializerOptions rootOptions = CreateBaseOptions();
        rootOptions.TypeInfoResolver = JsonTypeInfoResolver.Combine(natsContext, AgentSdkJsonContext.Default);
        return new SystemTextJsonAgentSerializer(rootOptions);
    }

    private static JsonSerializerOptions CreateBaseOptions() =>
        new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters =
            {
                new NatsAgentProviderIdJsonConverter(),
                new NatsReadOnlySetStringJsonConverter(),
                new NatsReadOnlySetAccountIdJsonConverter(),
            },
        };
}
