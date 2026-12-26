using System.Buffers;
using Microsoft.IO;

namespace AgentSdk.Mcp;

internal static class McpRecyclableStreams
{
    public static readonly RecyclableMemoryStreamManager Manager = new(new RecyclableMemoryStreamManager.Options
    {
        BlockSize = 16 * 1024,
        LargeBufferMultiple = 64 * 1024,
        MaximumBufferSize = 16 * 1024 * 1024,
        UseExponentialLargeBuffer = true,
        MaximumSmallPoolFreeBytes = 4 * 1024 * 1024,
        MaximumLargePoolFreeBytes = 16 * 1024 * 1024,
        GenerateCallStacks = false,
        AggressiveBufferReturn = false,
        ThrowExceptionOnToArray = true,
    });

    public static async ValueTask WriteSequenceAsync(
        Stream destination,
        ReadOnlySequence<byte> sequence,
        CancellationToken ct)
    {
        foreach (ReadOnlyMemory<byte> segment in sequence)
        {
            if (!segment.IsEmpty)
            {
                await destination.WriteAsync(segment, ct).ConfigureAwait(false);
            }
        }
    }

    public static bool TryGetFirstByte(ReadOnlySequence<byte> sequence, out byte value)
    {
        foreach (ReadOnlyMemory<byte> segment in sequence)
        {
            if (!segment.IsEmpty)
            {
                value = segment.Span[0];
                return true;
            }
        }

        value = 0;
        return false;
    }
}
