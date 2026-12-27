using System.Buffers;
using System.Runtime.CompilerServices;
using AgentSdk.Abstractions.Serialization;
using NATS.Client.Core;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// Cached <see cref="INatsSerializer{T}"/> adapter bridging <see cref="IAgentSerializer"/> directly
/// onto NATS's <see cref="IBufferWriter{T}"/> and <see cref="ReadOnlySequence{T}"/> wire buffers
/// without intermediate <c>byte[]</c> allocations on single-segment messages.
/// </summary>
/// <typeparam name="T">The wire payload type.</typeparam>
public sealed class AgentNatsSerializer<T> : INatsSerializer<T>
{
    private static readonly ConditionalWeakTable<IAgentSerializer, AgentNatsSerializer<T>> Cache = new();

    private readonly IAgentSerializer _serializer;
    private readonly INatsSerializer<T>? _next;

    /// <summary>
    /// Initializes a new instance of <see cref="AgentNatsSerializer{T}"/>.
    /// </summary>
    /// <param name="serializer">Underlying AOT-safe agent serializer.</param>
    /// <param name="next">Optional fallback serializer used when chained via <see cref="CombineWith"/>.</param>
    public AgentNatsSerializer(IAgentSerializer serializer, INatsSerializer<T>? next = null)
    {
        ArgumentNullException.ThrowIfNull(serializer);
        _serializer = serializer;
        _next = next;
    }

    /// <summary>
    /// Returns a cached <see cref="AgentNatsSerializer{T}"/> instance associated with <paramref name="serializer"/>.
    /// </summary>
    /// <param name="serializer">Underlying AOT-safe agent serializer.</param>
    /// <returns>The cached serializer adapter.</returns>
#pragma warning disable CA1000 // Generic cache factory scoped per closed T
    public static AgentNatsSerializer<T> GetOrCreate(IAgentSerializer serializer)
#pragma warning restore CA1000
    {
        ArgumentNullException.ThrowIfNull(serializer);
        return Cache.GetValue(serializer, static s => new AgentNatsSerializer<T>(s));
    }

    /// <inheritdoc />
    public void Serialize(IBufferWriter<byte> bufferWriter, T value)
    {
        ArgumentNullException.ThrowIfNull(bufferWriter);
        _serializer.Serialize(value, bufferWriter);
    }

    /// <inheritdoc />
    public T? Deserialize(in ReadOnlySequence<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return _next is not null ? _next.Deserialize(in buffer) : default;
        }

        if (buffer.IsSingleSegment)
        {
            return _serializer.Deserialize<T>(buffer.FirstSpan);
        }

        int length = checked((int)buffer.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            buffer.CopyTo(rented);
            return _serializer.Deserialize<T>(rented.AsSpan(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <inheritdoc />
    public INatsSerializer<T> CombineWith(INatsSerializer<T> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        return new AgentNatsSerializer<T>(_serializer, next);
    }
}
