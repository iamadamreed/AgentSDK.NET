using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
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

    private static readonly JsonWriterOptions DefaultWriterOptions = new()
    {
        Encoder = AgentSdkJsonContext.Default.Options.Encoder,
        Indented = AgentSdkJsonContext.Default.Options.WriteIndented,
        IndentCharacter = AgentSdkJsonContext.Default.Options.IndentCharacter,
        IndentSize = AgentSdkJsonContext.Default.Options.IndentSize,
        MaxDepth = AgentSdkJsonContext.Default.Options.MaxDepth,
        NewLine = AgentSdkJsonContext.Default.Options.NewLine,
        SkipValidation = true,
    };

    [ThreadStatic]
    private static Utf8JsonWriter? t_cachedWriter;

    private readonly JsonSerializerOptions _options;
    private readonly JsonSerializerContext[] _contexts;
    private readonly bool _isDefaultContextOnly;
    private readonly bool _useDefaultWriterOptions;
    private readonly JsonWriterOptions _writerOptions;

    /// <summary>
    /// Initializes a new instance using <see cref="AgentSdkJsonContext.Default"/> and any additional resolvers.
    /// </summary>
    /// <param name="additionalResolvers">Optional extra source-generated JSON type info resolvers.</param>
    public SystemTextJsonAgentSerializer(params IJsonTypeInfoResolver[] additionalResolvers)
    {
        ArgumentNullException.ThrowIfNull(additionalResolvers);

        List<JsonSerializerContext> contexts = new(additionalResolvers.Length + 1);
        foreach (IJsonTypeInfoResolver resolver in additionalResolvers)
        {
            if (resolver is JsonSerializerContext ctx)
            {
                contexts.Add(ctx);
            }
        }

        contexts.Add(AgentSdkJsonContext.Default);
        _contexts = [.. contexts];

        if (additionalResolvers.Length == 0)
        {
            _options = AgentSdkJsonContext.Default.Options;
            _isDefaultContextOnly = true;
        }
        else
        {
            _options = new JsonSerializerOptions(AgentSdkJsonContext.Default.Options)
            {
                TypeInfoResolver = JsonTypeInfoResolver.Combine([.. additionalResolvers, AgentSdkJsonContext.Default]),
            };
        }

        _writerOptions = CreateWriterOptions(_options);
        _useDefaultWriterOptions = MatchesDefaultWriterOptions(_options);
    }

    /// <summary>
    /// Initializes a new instance wrapping pre-configured <see cref="JsonSerializerOptions"/>.
    /// </summary>
    /// <param name="options">Configured options carrying an AOT-safe <see cref="IJsonTypeInfoResolver"/>.</param>
    public SystemTextJsonAgentSerializer(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _contexts = options.TypeInfoResolver is JsonSerializerContext ctx ? [ctx] : [];
        _writerOptions = CreateWriterOptions(options);
        _useDefaultWriterOptions = MatchesDefaultWriterOptions(options);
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
        if (_useDefaultWriterOptions)
        {
            Utf8JsonWriter? cached = t_cachedWriter;
            if (cached is not null)
            {
                t_cachedWriter = null;
                cached.Reset(writer);
            }
            else
            {
                cached = new Utf8JsonWriter(writer, DefaultWriterOptions);
            }

            try
            {
                JsonSerializer.Serialize(cached, value, typeInfo);
            }
            finally
            {
                cached.Reset();
                t_cachedWriter = cached;
            }

            return;
        }

        using Utf8JsonWriter jsonWriter = new(writer, _writerOptions);
        JsonSerializer.Serialize(jsonWriter, value, typeInfo);
    }

    /// <inheritdoc />
    public T Deserialize<T>(ReadOnlySpan<byte> payload)
    {
        JsonTypeInfo<T> typeInfo = GetRequiredTypeInfo<T>();
        T? result = JsonSerializer.Deserialize(payload, typeInfo);
        return result ?? throw new JsonException($"Deserialized '{typeof(T).Name}' payload was null.");
    }

    private static JsonWriterOptions CreateWriterOptions(JsonSerializerOptions options)
        => new()
        {
            Encoder = options.Encoder,
            Indented = options.WriteIndented,
            IndentCharacter = options.IndentCharacter,
            IndentSize = options.IndentSize,
            MaxDepth = options.MaxDepth,
            NewLine = options.NewLine,
            SkipValidation = true,
        };

    private static bool MatchesDefaultWriterOptions(JsonSerializerOptions options)
    {
        JsonSerializerOptions defaultOptions = AgentSdkJsonContext.Default.Options;
        return ReferenceEquals(options.Encoder, defaultOptions.Encoder)
            && options.WriteIndented == defaultOptions.WriteIndented
            && options.IndentCharacter == defaultOptions.IndentCharacter
            && options.IndentSize == defaultOptions.IndentSize
            && options.MaxDepth == defaultOptions.MaxDepth
            && string.Equals(options.NewLine, defaultOptions.NewLine, StringComparison.Ordinal);
    }

    private JsonTypeInfo<T> GetRequiredTypeInfo<T>()
    {
        if (_isDefaultContextOnly && DefaultTypeInfoCache<T>.TypeInfo is { } defaultTypeInfo)
        {
            return defaultTypeInfo;
        }

        foreach (JsonSerializerContext context in _contexts)
        {
            if (context.GetTypeInfo(typeof(T)) is JsonTypeInfo<T> contextTypeInfo)
            {
                return contextTypeInfo;
            }
        }

#if NET11_0_OR_GREATER
        if (_options.TryGetTypeInfo<T>(out JsonTypeInfo<T>? typed))
        {
            return typed;
        }
#else
        if (_options.TryGetTypeInfo(typeof(T), out JsonTypeInfo? info) && info is JsonTypeInfo<T> typed)
        {
            return typed;
        }
#endif

        throw new InvalidOperationException(
            $"No source-generated JsonTypeInfo is registered for '{typeof(T).FullName}'.");
    }

    private static class DefaultTypeInfoCache<T>
    {
        public static readonly JsonTypeInfo<T>? TypeInfo =
            AgentSdkJsonContext.Default.GetTypeInfo(typeof(T)) as JsonTypeInfo<T>;
    }
}
