using System.Buffers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.IO;

namespace AgentSdk.Mcp;

internal static class McpJsonRpcWriter
{
    public static async Task WriteErrorAsync(
        HttpResponse response,
        string? idRawJson,
        int code,
        string message,
        CancellationToken ct)
    {
        RecyclableMemoryStream buffer = McpRecyclableStreams.Manager.GetStream("mcp.error");
        await using (buffer.ConfigureAwait(false))
        {
            WriteErrorPayload(buffer, idRawJson, code, message);
            response.ContentType = "application/json";
            await McpRecyclableStreams.WriteSequenceAsync(response.Body, buffer.GetReadOnlySequence(), ct)
                .ConfigureAwait(false);
        }
    }

    private static void WriteErrorPayload(
        RecyclableMemoryStream buffer,
        string? idRawJson,
        int code,
        string message)
    {
        Utf8JsonWriter writer = McpRecyclableStreams.RentWriter(buffer);
        try
        {
            writer.WriteStartObject();
            writer.WritePropertyName("error"u8);
            writer.WriteStartObject();
            writer.WriteNumber("code"u8, code);
            writer.WriteString("message"u8, message);
            writer.WriteEndObject();
            writer.WritePropertyName("id"u8);
            if (idRawJson is not null)
            {
                writer.WriteRawValue(idRawJson);
            }
            else
            {
                writer.WriteNullValue();
            }

            writer.WriteString("jsonrpc"u8, "2.0"u8);
            writer.WriteEndObject();
            writer.Flush();
        }
        finally
        {
            McpRecyclableStreams.ReturnWriter(writer);
        }
    }

    public static void AppendSseItemUtf8(
        IBufferWriter<byte> buffer,
        string? eventType,
        string? eventId,
        ReadOnlySequence<byte> data)
    {
        if (!string.IsNullOrEmpty(eventType)
            && !string.Equals(eventType, SseParser.EventTypeDefault, StringComparison.Ordinal))
        {
            buffer.Write("event: "u8);
            WriteUtf8(buffer, eventType);
            WriteNewLine(buffer);
        }

        if (!string.IsNullOrEmpty(eventId))
        {
            buffer.Write("id: "u8);
            WriteUtf8(buffer, eventId);
            WriteNewLine(buffer);
        }

        if (data.IsSingleSegment)
        {
            AppendSseDataLinesUtf8(buffer, data.FirstSpan);
        }
        else
        {
            AppendSseDataLinesUtf8(buffer, data);
        }

        WriteNewLine(buffer);
    }

    public static void AppendSseDataLinesUtf8(IBufferWriter<byte> buffer, ReadOnlySpan<byte> data)
    {
        int start = 0;
        while (true)
        {
            int newline = data[start..].IndexOf((byte)'\n');
            if (newline < 0)
            {
                ReadOnlySpan<byte> tail = data[start..];
                if (tail.Length > 0 && tail[^1] == (byte)'\r')
                {
                    tail = tail[..^1];
                }

                buffer.Write("data: "u8);
                buffer.Write(tail);
                WriteNewLine(buffer);
                return;
            }

            ReadOnlySpan<byte> line = data.Slice(start, newline);
            if (line.Length > 0 && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            buffer.Write("data: "u8);
            buffer.Write(line);
            WriteNewLine(buffer);
            start += newline + 1;
        }
    }

    private static void AppendSseDataLinesUtf8(IBufferWriter<byte> buffer, ReadOnlySequence<byte> data)
    {
        SequenceReader<byte> reader = new(data);
        while (!reader.End)
        {
            buffer.Write("data: "u8);
            if (reader.TryReadTo(out ReadOnlySequence<byte> line, (byte)'\n', advancePastDelimiter: true))
            {
                WriteSequenceTrimmingTrailingCr(buffer, line);
                WriteNewLine(buffer);
            }
            else
            {
                ReadOnlySequence<byte> tail = reader.UnreadSequence;
                WriteSequenceTrimmingTrailingCr(buffer, tail);
                WriteNewLine(buffer);
                return;
            }
        }
    }

    private static void WriteSequenceTrimmingTrailingCr(IBufferWriter<byte> buffer, ReadOnlySequence<byte> line)
    {
        if (line.IsEmpty)
        {
            return;
        }

        long length = line.Length;
        if (line.Slice(length - 1, 1).FirstSpan[0] == (byte)'\r')
        {
            line = line.Slice(0, length - 1);
        }

        foreach (ReadOnlyMemory<byte> segment in line)
        {
            if (!segment.IsEmpty)
            {
                buffer.Write(segment.Span);
            }
        }
    }

    private static void WriteUtf8(IBufferWriter<byte> buffer, ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        Span<byte> dest = buffer.GetSpan(maxBytes);
        int written = Encoding.UTF8.GetBytes(text, dest);
        buffer.Advance(written);
    }

    private static void WriteNewLine(IBufferWriter<byte> buffer)
    {
        Span<byte> dest = buffer.GetSpan(1);
        dest[0] = (byte)'\n';
        buffer.Advance(1);
    }
}
