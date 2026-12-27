using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;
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

    [ThreadStatic]
    private static Utf8JsonWriter? t_writer;

    public static Utf8JsonWriter RentWriter(IBufferWriter<byte> destination)
    {
        Utf8JsonWriter? writer = t_writer;
        t_writer = null;
        if (writer is null)
        {
            return new Utf8JsonWriter(destination);
        }

        writer.Reset(destination);
        return writer;
    }

    public static void ReturnWriter(Utf8JsonWriter writer)
    {
        writer.Reset(Stream.Null);
        t_writer = writer;
    }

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

    public static void WriteSequence(Stream destination, ReadOnlySequence<byte> sequence)
    {
        foreach (ReadOnlyMemory<byte> segment in sequence)
        {
            if (!segment.IsEmpty)
            {
                destination.Write(segment.Span);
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

    public static byte[] CopySequenceToArray(ReadOnlySequence<byte> sequence)
    {
        if (sequence.IsEmpty)
        {
            return [];
        }

        byte[] result = new byte[sequence.Length];
        sequence.CopyTo(result);
        return result;
    }

    public static string GetString(ReadOnlySequence<byte> sequence) =>
        sequence.IsEmpty ? string.Empty : Encoding.UTF8.GetString(sequence);

    public sealed class RecyclableStreamHttpContent : HttpContent
    {
        private readonly RecyclableMemoryStream _stream;
        private readonly bool _ownsStream;

        public RecyclableStreamHttpContent(RecyclableMemoryStream stream, bool ownsStream = false)
        {
            ArgumentNullException.ThrowIfNull(stream);
            _stream = stream;
            _ownsStream = ownsStream;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken)
        {
            await WriteSequenceAsync(stream, _stream.GetReadOnlySequence(), cancellationToken).ConfigureAwait(false);
        }

        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            WriteSequence(stream, _stream.GetReadOnlySequence());

        protected override bool TryComputeLength(out long length)
        {
            length = _stream.Length;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _ownsStream)
            {
                _stream.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
