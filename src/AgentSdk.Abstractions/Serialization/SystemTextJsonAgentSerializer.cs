using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace AgentSdk.Abstractions.Serialization;

/// <summary>
/// Default AOT-safe <see cref="IAgentSerializer"/> backed by source-generated <see cref="JsonTypeInfo{T}"/> metadata.
/// </summary>
public sealed class SystemTextJsonAgentSerializer : IAgentSerializer
{
    /// <summary>The default MIME content type.</summary>
    public const string DefaultContentType = "application/json";

    /// <summary>The default wire schema version.</summary>
    public const string DefaultSchemaVersion = "1.0";

    private readonly JsonSerializerOptions _options;

    /// <summary>
    /// Initializes a new instance using <see cref="AgentSdkJsonContext.Default"/> and any additional resolvers.
    /// </summary>
    /// <param name="additionalResolvers">Optional extra source-generated JSON type info resolvers.</param>
    public SystemTextJsonAgentSerializer(params IJsonTypeInfoResolver[] additionalResolvers)
    {
        ArgumentNullException.ThrowIfNull(additionalResolvers);

        IJsonTypeInfoResolver resolver = additionalResolvers.Length == 0
            ? AgentSdkJsonContext.Default
            : JsonTypeInfoResolver.Combine([.. additionalResolvers, AgentSdkJsonContext.Default]);

        _options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = resolver,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
    }

    /// <summary>
    /// Initializes a new instance wrapping pre-configured <see cref="JsonSerializerOptions"/>.
    /// </summary>
    /// <param name="options">Configured options carrying an AOT-safe <see cref="IJsonTypeInfoResolver"/>.</param>
    public SystemTextJsonAgentSerializer(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <inheritdoc />
    public string ContentType => DefaultContentType;

    /// <inheritdoc />
    public string SchemaVersion => DefaultSchemaVersion;

    /// <inheritdoc />
    public ReadOnlyMemory<byte> Serialize<T>(T value)
    {
        JsonTypeInfo<T> typeInfo = GetRequiredTypeInfo<T>();
        return JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
    }

    /// <inheritdoc />
    public void Serialize<T>(T value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        JsonTypeInfo<T> typeInfo = GetRequiredTypeInfo<T>();
        JsonWriterOptions writerOptions = new()
        {
            Encoder = _options.Encoder,
            Indented = _options.WriteIndented,
            IndentCharacter = _options.IndentCharacter,
            IndentSize = _options.IndentSize,
            MaxDepth = _options.MaxDepth,
            NewLine = _options.NewLine,
        };

        using Utf8JsonWriter jsonWriter = new(writer, writerOptions);
        JsonSerializer.Serialize(jsonWriter, value, typeInfo);
    }

    /// <inheritdoc />
    public T Deserialize<T>(ReadOnlySpan<byte> payload)
    {
        JsonTypeInfo<T> typeInfo = GetRequiredTypeInfo<T>();
        T? result = JsonSerializer.Deserialize(payload, typeInfo);
        return result ?? throw new JsonException($"Deserialized '{typeof(T).Name}' payload was null.");
    }

    private JsonTypeInfo<T> GetRequiredTypeInfo<T>()
    {
        if (!_options.TryGetTypeInfo(typeof(T), out JsonTypeInfo? info) || info is not JsonTypeInfo<T> typed)
        {
            throw new InvalidOperationException(
                $"No source-generated JsonTypeInfo is registered for '{typeof(T).FullName}'.");
        }

        return typed;
    }
}
