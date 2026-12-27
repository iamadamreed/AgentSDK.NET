#if !NETSTANDARD2_0
using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
#endif

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Immutable, self-contained Behavior Tree genome combining a root node, named subtrees,
/// sandbox execution limits, and lineage metadata.
/// </summary>
public sealed record BehaviorTreeDefinition
{
    private static readonly IReadOnlyDictionary<string, BehaviorNode> EmptyNodes =
        new Dictionary<string, BehaviorNode>(StringComparer.Ordinal);

    /// <summary>Gets the unique flow identifier.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the flow version string.</summary>
    public string Version { get; init; } = "1.0.0";

    /// <summary>Gets the optional parent flow hash for evolutionary lineage tracking.</summary>
    public string? ParentFlowHash { get; init; }

    /// <summary>Gets optional documentation rationale included in <see cref="ComputeHash"/>.</summary>
    public string? Doc { get; init; }

    /// <summary>Gets the root Behavior Tree node.</summary>
    public required BehaviorNode Root { get; init; }

    /// <summary>Gets the map of named reusable nodes referenced by <see cref="BehaviorChild"/>, <see cref="UseNode"/>, or <see cref="NextTarget"/>.</summary>
    public IReadOnlyDictionary<string, BehaviorNode> Nodes { get; init; } = EmptyNodes;

    /// <summary>Gets the sandbox execution limits enforced on every tick.</summary>
    public BehaviorLimits Limits { get; init; } = new();

#if !NETSTANDARD2_0
    /// <summary>
    /// Computes the deterministic lowercase SHA-256 hex digest of this definition's canonical JSON.
    /// </summary>
    public string ComputeHash()
    {
        PooledByteBuffer buffer = new(1024);
        try
        {
            using (Utf8JsonWriter writer = new(buffer))
            {
                JsonSerializer.Serialize(writer, this, BehaviorTreeJsonContext.Default.BehaviorTreeDefinition);
            }

            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(buffer.WrittenSpan, hash);
            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            buffer.Dispose();
        }
    }

    private sealed class PooledByteBuffer(int initialCapacity) : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        private int _written;

        public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

        public void Advance(int count) => _written += count;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsSpan(_written);
        }

        private void EnsureCapacity(int sizeHint)
        {
            int needed = sizeHint > 0 ? sizeHint : 256;
            if (_buffer.Length - _written >= needed)
            {
                return;
            }

            int nextSize = Math.Max(_buffer.Length * 2, _written + needed);
            byte[] next = ArrayPool<byte>.Shared.Rent(nextSize);
            _buffer.AsSpan(0, _written).CopyTo(next);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = next;
        }

        public void Dispose()
        {
            byte[] toReturn = _buffer;
            _buffer = [];
            if (toReturn.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(toReturn);
            }
        }
    }
#endif
}
