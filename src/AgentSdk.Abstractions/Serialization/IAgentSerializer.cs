using System.Buffers;

namespace AgentSdk.Abstractions.Serialization;

/// <summary>
/// Pluggable, NativeAOT-safe wire serializer for AgentSDK.NET transport payloads.
/// </summary>
public interface IAgentSerializer
{
    /// <summary>Gets the MIME content type produced by this serializer (for example <c>application/json</c>).</summary>
    string ContentType { get; }

    /// <summary>Gets the wire schema version header value emitted with serialized payloads.</summary>
    string SchemaVersion { get; }

    /// <summary>Serializes <paramref name="value"/> to UTF-8 or binary wire bytes.</summary>
    /// <typeparam name="T">The payload type.</typeparam>
    /// <param name="value">The value to serialize.</param>
    /// <returns>The serialized payload bytes.</returns>
    ReadOnlyMemory<byte> Serialize<T>(T value);

    /// <summary>Serializes <paramref name="value"/> directly into <paramref name="writer"/>.</summary>
    /// <typeparam name="T">The payload type.</typeparam>
    /// <param name="value">The value to serialize.</param>
    /// <param name="writer">The buffer writer receiving the serialized bytes.</param>
    void Serialize<T>(T value, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.Write(Serialize(value).Span);
    }

    /// <summary>Deserializes a wire payload into <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The expected payload type.</typeparam>
    /// <param name="payload">The raw wire bytes.</param>
    /// <returns>The deserialized value.</returns>
    T Deserialize<T>(ReadOnlySpan<byte> payload);
}
