using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Framing;

/// <summary>
/// Reads newline-delimited UTF-8 frames from a <see cref="Stream"/> using <see cref="PipeReader"/>,
/// stripping trailing carriage returns and assigning monotonic 1-based line numbers.
/// </summary>
/// <remarks>
/// Framing enforces a hard ceiling of <see cref="DefaultMaxLineBytes"/> (or the configured <c>maxLineBytes</c>)
/// excluding line terminators so a peer that omits newlines cannot trigger unbounded buffer growth.
/// A final unterminated chunk at EOF is flushed as the last line with the next sequential line number.
/// </remarks>
public sealed class Utf8LinePipeReader
{
    /// <summary>
    /// Default maximum permitted line payload length in bytes (16 MiB).
    /// </summary>
    public const int DefaultMaxLineBytes = 16 * 1024 * 1024;

    private readonly PipeReader _reader;
    private readonly TimeProvider _timeProvider;
    private readonly int _maxLineBytes;

    /// <summary>
    /// Initializes a new instance of the <see cref="Utf8LinePipeReader"/> class.
    /// </summary>
    /// <param name="stream">The readable byte stream containing newline-delimited UTF-8 frames.</param>
    /// <param name="timeProvider">Optional clock used to timestamp each line as it is read.</param>
    /// <param name="maxLineBytes">Maximum allowed payload bytes per line excluding line terminators.</param>
    public Utf8LinePipeReader(
        Stream stream,
        TimeProvider? timeProvider = null,
        int maxLineBytes = DefaultMaxLineBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineBytes);

        _reader = PipeReader.Create(stream, new StreamPipeReaderOptions(bufferSize: 4096, leaveOpen: true));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _maxLineBytes = maxLineBytes;
    }

    /// <summary>
    /// Streams numbered UTF-8 lines until end-of-stream or cancellation.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>An asynchronous sequence of 1-based timestamped lines.</returns>
    /// <exception cref="AgentProtocolException">Thrown when a line exceeds the configured maximum byte length.</exception>
    public async IAsyncEnumerable<TimestampedLine> ReadLinesAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        ulong lineNumber = 0;
        Exception? completionError = null;
        List<ReadOnlyMemory<byte>>? reusableLines = null;

        try
        {
            while (true)
            {
                ReadResult result = await _reader.ReadAsync(ct).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;
                reusableLines?.Clear();

                int lineCount = ParseChunk(
                    ref buffer,
                    result.IsCompleted,
                    _maxLineBytes,
                    out ReadOnlyMemory<byte> singleLine,
                    ref reusableLines);

                _reader.AdvanceTo(buffer.Start, buffer.End);

                if (lineCount > 0)
                {
                    bool batchTimestamp = ReferenceEquals(_timeProvider, TimeProvider.System);
                    DateTimeOffset chunkTimestampUtc = batchTimestamp ? _timeProvider.GetUtcNow() : default;
                    if (lineCount == 1)
                    {
                        lineNumber++;
                        yield return new TimestampedLine(lineNumber, batchTimestamp ? chunkTimestampUtc : _timeProvider.GetUtcNow(), singleLine);
                    }
                    else if (reusableLines is not null)
                    {
                        for (int i = 0; i < reusableLines.Count; i++)
                        {
                            lineNumber++;
                            yield return new TimestampedLine(lineNumber, batchTimestamp ? chunkTimestampUtc : _timeProvider.GetUtcNow(), reusableLines[i]);
                        }
                    }
                }

                if (result.IsCompleted)
                {
                    break;
                }
            }
        }
        finally
        {
            await _reader.CompleteAsync(completionError).ConfigureAwait(false);
        }
    }

    internal async IAsyncEnumerable<string> ReadLinesAsStringsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        Exception? completionError = null;
        List<string>? reusableLines = null;

        try
        {
            while (true)
            {
                ReadResult result = await _reader.ReadAsync(ct).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;
                reusableLines?.Clear();

                int lineCount = ParseChunkAsStrings(
                    ref buffer,
                    result.IsCompleted,
                    _maxLineBytes,
                    out string singleLine,
                    ref reusableLines);

                _reader.AdvanceTo(buffer.Start, buffer.End);

                if (lineCount == 1)
                {
                    yield return singleLine;
                }
                else if (lineCount > 1 && reusableLines is not null)
                {
                    for (int i = 0; i < reusableLines.Count; i++)
                    {
                        yield return reusableLines[i];
                    }
                }

                if (result.IsCompleted)
                {
                    break;
                }
            }
        }
        finally
        {
            await _reader.CompleteAsync(completionError).ConfigureAwait(false);
        }
    }

    private static int ParseChunkAsStrings(
        ref ReadOnlySequence<byte> buffer,
        bool isCompleted,
        int maxLineBytes,
        out string singleLine,
        ref List<string>? lines)
    {
        singleLine = string.Empty;
        int lineCount = 0;

        while (TryExtractLineAsString(ref buffer, maxLineBytes, out string text))
        {
            AppendLine(text, ref singleLine, ref lines, ref lineCount);
        }

        if (isCompleted && !buffer.IsEmpty)
        {
            string tail = DecodeAndValidateLine(buffer, maxLineBytes);
            AppendLine(tail, ref singleLine, ref lines, ref lineCount);
            buffer = buffer.Slice(buffer.End);
        }

        if (!isCompleted && buffer.Length > maxLineBytes + 1)
        {
            throw new AgentProtocolException(
                $"Wire frame exceeded maximum line length of {maxLineBytes} bytes without a newline terminator.");
        }

        return lineCount;
    }

    private static void AppendLine<T>(
        T payload,
        ref T singleLine,
        ref List<T>? lines,
        ref int lineCount)
    {
        if (lineCount == 0)
        {
            singleLine = payload;
        }
        else
        {
            if (lines is null)
            {
                lines = [singleLine];
            }
            else if (lineCount == 1)
            {
                lines.Add(singleLine);
            }

            lines.Add(payload);
        }

        lineCount++;
    }

    private static bool TryExtractLineAsString(
        ref ReadOnlySequence<byte> buffer,
        int maxLineBytes,
        out string text)
    {
        SequenceReader<byte> reader = new(buffer);
        if (!reader.TryReadTo(out ReadOnlySequence<byte> line, (byte)'\n', advancePastDelimiter: true))
        {
            text = string.Empty;
            return false;
        }

        text = DecodeAndValidateLine(line, maxLineBytes);
        buffer = buffer.Slice(reader.Position);
        return true;
    }

    private static string DecodeAndValidateLine(ReadOnlySequence<byte> line, int maxLineBytes)
    {
        line = TrimTrailingCarriageReturn(line);

        if (line.Length > maxLineBytes)
        {
            throw new AgentProtocolException(
                $"Wire frame exceeded maximum line length of {maxLineBytes} bytes (actual: {line.Length} bytes).");
        }

        return line.IsEmpty ? string.Empty : Encoding.UTF8.GetString(in line);
    }

    private static int ParseChunk(
        ref ReadOnlySequence<byte> buffer,
        bool isCompleted,
        int maxLineBytes,
        out ReadOnlyMemory<byte> singleLine,
        ref List<ReadOnlyMemory<byte>>? lines)
    {
        singleLine = ReadOnlyMemory<byte>.Empty;
        int lineCount = 0;

        while (TryExtractLine(ref buffer, maxLineBytes, out ReadOnlyMemory<byte> payload))
        {
            AppendLine(payload, ref singleLine, ref lines, ref lineCount);
        }

        if (isCompleted && !buffer.IsEmpty)
        {
            // Flush a final unterminated frame at EOF so trailing diagnostics or protocol lines are not dropped.
            ReadOnlyMemory<byte> tail = CopyAndValidateLine(buffer, maxLineBytes);
            AppendLine(tail, ref singleLine, ref lines, ref lineCount);
            buffer = buffer.Slice(buffer.End);
        }

        // Allow +1 byte before a newline arrives to accommodate a trailing '\r' in CRLF frames.
        if (!isCompleted && buffer.Length > maxLineBytes + 1)
        {
            throw new AgentProtocolException(
                $"Wire frame exceeded maximum line length of {maxLineBytes} bytes without a newline terminator.");
        }

        return lineCount;
    }

    private static void AppendLine(
        ReadOnlyMemory<byte> payload,
        ref ReadOnlyMemory<byte> singleLine,
        ref List<ReadOnlyMemory<byte>>? lines,
        ref int lineCount) =>
        AppendLine<ReadOnlyMemory<byte>>(payload, ref singleLine, ref lines, ref lineCount);

    private static bool TryExtractLine(
        ref ReadOnlySequence<byte> buffer,
        int maxLineBytes,
        out ReadOnlyMemory<byte> payload)
    {
        SequenceReader<byte> reader = new(buffer);
        if (!reader.TryReadTo(out ReadOnlySequence<byte> line, (byte)'\n', advancePastDelimiter: true))
        {
            payload = ReadOnlyMemory<byte>.Empty;
            return false;
        }

        payload = CopyAndValidateLine(line, maxLineBytes);
        buffer = buffer.Slice(reader.Position);
        return true;
    }

    private static ReadOnlyMemory<byte> CopyAndValidateLine(ReadOnlySequence<byte> line, int maxLineBytes)
    {
        line = TrimTrailingCarriageReturn(line);

        if (line.Length > maxLineBytes)
        {
            throw new AgentProtocolException(
                $"Wire frame exceeded maximum line length of {maxLineBytes} bytes (actual: {line.Length} bytes).");
        }

        return line.IsEmpty ? ReadOnlyMemory<byte>.Empty : line.ToArray();
    }

    private static ReadOnlySequence<byte> TrimTrailingCarriageReturn(ReadOnlySequence<byte> line)
    {
        if (line.Length == 0)
        {
            return line;
        }

        if (line.IsSingleSegment)
        {
            ReadOnlySpan<byte> span = line.FirstSpan;
            return span[^1] == (byte)'\r' ? line.Slice(0, span.Length - 1) : line;
        }

        return line.Slice(line.Length - 1, 1).FirstSpan[0] == (byte)'\r'
            ? line.Slice(0, line.Length - 1)
            : line;
    }
}
