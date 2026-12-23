using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Framing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class Utf8LinePipeReaderTests
{
    [Test]
    public async Task Reads_ChunkSplit_Multibyte_Utf8_Lines_With_1Based_LineNumbers_And_Timestamps()
    {
        DateTimeOffset start = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        FakeTimeProvider timeProvider = new(start);

        byte[] payload = Encoding.UTF8.GetBytes("alpha\nbeta-π-✓\ngamma");
        // Split right inside multi-byte UTF-8 sequences (2-byte 'π' and 3-byte '✓') and across lines.
        byte[][] chunks = SplitIntoChunks(payload, chunkSize: 3);
        using ChunkedMemoryStream stream = new(chunks, onRead: index =>
        {
            if (index > 0)
            {
                timeProvider.Advance(TimeSpan.FromSeconds(1));
            }
        });

        Utf8LinePipeReader reader = new(stream, timeProvider);
        List<TimestampedLine> lines = [];

        await foreach (TimestampedLine line in reader.ReadLinesAsync().ConfigureAwait(false))
        {
            lines.Add(line);
        }

        await Assert.That(lines.Count).IsEqualTo(3);

        await Assert.That(lines[0].LineNumber).IsEqualTo(1UL);
        await Assert.That(Encoding.UTF8.GetString(lines[0].Payload.Span)).IsEqualTo("alpha");
        await Assert.That(lines[0].ReadAtUtc).IsGreaterThanOrEqualTo(start);

        await Assert.That(lines[1].LineNumber).IsEqualTo(2UL);
        await Assert.That(Encoding.UTF8.GetString(lines[1].Payload.Span)).IsEqualTo("beta-π-✓");
        await Assert.That(lines[1].ReadAtUtc).IsGreaterThanOrEqualTo(lines[0].ReadAtUtc);

        await Assert.That(lines[2].LineNumber).IsEqualTo(3UL);
        await Assert.That(Encoding.UTF8.GetString(lines[2].Payload.Span)).IsEqualTo("gamma");
        await Assert.That(lines[2].ReadAtUtc).IsGreaterThanOrEqualTo(lines[1].ReadAtUtc);
    }

    [Test]
    public async Task Strips_CrLf_Including_Split_Across_Chunk_Boundary_And_Preserves_Empty_Lines()
    {
        DateTimeOffset start = new(2026, 12, 22, 13, 0, 0, TimeSpan.Zero);
        FakeTimeProvider timeProvider = new(start);

        byte[][] chunks =
        [
            Encoding.UTF8.GetBytes("first\r"),
            Encoding.UTF8.GetBytes("\n\r\nsecond\r\nthird\r"),
        ];

        using ChunkedMemoryStream stream = new(chunks);
        Utf8LinePipeReader reader = new(stream, timeProvider);
        List<TimestampedLine> lines = [];

        await foreach (TimestampedLine line in reader.ReadLinesAsync().ConfigureAwait(false))
        {
            lines.Add(line);
        }

        await Assert.That(lines.Count).IsEqualTo(4);
        await Assert.That(lines[0].LineNumber).IsEqualTo(1UL);
        await Assert.That(Encoding.UTF8.GetString(lines[0].Payload.Span)).IsEqualTo("first");
        await Assert.That(lines[1].LineNumber).IsEqualTo(2UL);
        await Assert.That(lines[1].Payload.IsEmpty).IsTrue();
        await Assert.That(lines[2].LineNumber).IsEqualTo(3UL);
        await Assert.That(Encoding.UTF8.GetString(lines[2].Payload.Span)).IsEqualTo("second");
        await Assert.That(lines[3].LineNumber).IsEqualTo(4UL);
        await Assert.That(Encoding.UTF8.GetString(lines[3].Payload.Span)).IsEqualTo("third");
    }

    [Test]
    public async Task Assigns_Deterministic_FakeTimeProvider_Timestamp_Per_Line()
    {
        DateTimeOffset t0 = new(2026, 12, 22, 14, 0, 0, TimeSpan.Zero);
        FakeTimeProvider timeProvider = new(t0);
        using MemoryStream stream = new(Encoding.UTF8.GetBytes("line-1\nline-2\n"));
        Utf8LinePipeReader reader = new(stream, timeProvider);

        List<TimestampedLine> lines = [];
        await foreach (TimestampedLine line in reader.ReadLinesAsync().ConfigureAwait(false))
        {
            lines.Add(line);
            timeProvider.Advance(TimeSpan.FromSeconds(5));
        }

        await Assert.That(lines.Count).IsEqualTo(2);
        await Assert.That(lines[0].ReadAtUtc).IsEqualTo(t0);
        await Assert.That(lines[1].ReadAtUtc).IsEqualTo(t0.AddSeconds(5));
    }

    [Test]
    public async Task Line_Exceeding_MaxLineBytes_With_Newline_Throws_AgentProtocolException()
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes("123456789\n"));
        Utf8LinePipeReader reader = new(stream, maxLineBytes: 8);

        await Assert.That(async () =>
        {
            await foreach (TimestampedLine _ in reader.ReadLinesAsync().ConfigureAwait(false))
            {
            }
        }).Throws<AgentProtocolException>();
    }

    [Test]
    public async Task Unterminated_Chunk_Exceeding_MaxLineBytes_Throws_AgentProtocolException()
    {
        byte[][] chunks =
        [
            Encoding.UTF8.GetBytes("123456"),
            Encoding.UTF8.GetBytes("7890"),
            Encoding.UTF8.GetBytes("abcd"),
        ];

        using ChunkedMemoryStream stream = new(chunks);
        Utf8LinePipeReader reader = new(stream, maxLineBytes: 8);

        await Assert.That(async () =>
        {
            await foreach (TimestampedLine _ in reader.ReadLinesAsync().ConfigureAwait(false))
            {
            }
        }).Throws<AgentProtocolException>();
    }

    [Test]
    public async Task Line_At_Exact_MaxLineBytes_With_CrLf_Succeeds()
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes("12345678\r\n"));
        Utf8LinePipeReader reader = new(stream, maxLineBytes: 8);
        List<TimestampedLine> lines = [];

        await foreach (TimestampedLine line in reader.ReadLinesAsync().ConfigureAwait(false))
        {
            lines.Add(line);
        }

        await Assert.That(lines.Count).IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString(lines[0].Payload.Span)).IsEqualTo("12345678");
    }

    private static byte[][] SplitIntoChunks(byte[] source, int chunkSize)
    {
        List<byte[]> chunks = [];
        for (int offset = 0; offset < source.Length; offset += chunkSize)
        {
            int count = Math.Min(chunkSize, source.Length - offset);
            byte[] chunk = new byte[count];
            Array.Copy(source, offset, chunk, 0, count);
            chunks.Add(chunk);
        }

        return [.. chunks];
    }

    private sealed class ChunkedMemoryStream(byte[][] chunks, Action<int>? onRead = null) : Stream
    {
        private int _chunkIndex;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_chunkIndex >= chunks.Length)
            {
                return ValueTask.FromResult(0);
            }

            byte[] chunk = chunks[_chunkIndex];
            onRead?.Invoke(_chunkIndex);
            _chunkIndex++;

            chunk.CopyTo(buffer.Span);
            return ValueTask.FromResult(chunk.Length);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
