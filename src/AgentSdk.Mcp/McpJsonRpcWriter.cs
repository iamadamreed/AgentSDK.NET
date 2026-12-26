using System.Buffers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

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
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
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
        }

        response.ContentType = "application/json";
        await response.Body.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
    }

    public static void AppendSseItemUtf8(
        ArrayBufferWriter<byte> buffer,
        SseItem<string> item,
        Func<ReadOnlyMemory<byte>, ArrayBufferWriter<byte>, bool>? tryTransformJson)
    {
        if (!string.IsNullOrEmpty(item.EventType)
            && !string.Equals(item.EventType, SseParser.EventTypeDefault, StringComparison.Ordinal))
        {
            WriteUtf8(buffer, "event: "u8);
            WriteUtf8(buffer, item.EventType);
            WriteNewLine(buffer);
        }

        if (!string.IsNullOrEmpty(item.EventId))
        {
            WriteUtf8(buffer, "id: "u8);
            WriteUtf8(buffer, item.EventId);
            WriteNewLine(buffer);
        }

        string data = item.Data;
        if (tryTransformJson is not null && !string.IsNullOrWhiteSpace(data) && data[0] is '{' or '[')
        {
            byte[] utf8Bytes = Encoding.UTF8.GetBytes(data);
            ArrayBufferWriter<byte> transformed = new(utf8Bytes.Length);
            if (tryTransformJson(utf8Bytes, transformed))
            {
                AppendSseDataLinesUtf8(buffer, transformed.WrittenSpan);
                WriteNewLine(buffer);
                return;
            }
        }

        AppendSseDataLines(buffer, data);
        WriteNewLine(buffer);
    }

    public static void AppendSseDataLinesUtf8(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> data)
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

                WriteUtf8(buffer, "data: "u8);
                buffer.Write(tail);
                WriteNewLine(buffer);
                return;
            }

            ReadOnlySpan<byte> line = data.Slice(start, newline);
            if (line.Length > 0 && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            WriteUtf8(buffer, "data: "u8);
            buffer.Write(line);
            WriteNewLine(buffer);
            start += newline + 1;
        }
    }

    private static void AppendSseDataLines(ArrayBufferWriter<byte> buffer, string data)
    {
        int start = 0;
        while (true)
        {
            int newline = data.IndexOf('\n', start);
            if (newline < 0)
            {
                ReadOnlySpan<char> tail = data.AsSpan(start);
                if (tail.EndsWith("\r", StringComparison.Ordinal))
                {
                    tail = tail[..^1];
                }

                WriteUtf8(buffer, "data: "u8);
                WriteUtf8(buffer, tail);
                WriteNewLine(buffer);
                return;
            }

            ReadOnlySpan<char> line = data.AsSpan(start, newline - start);
            if (line.EndsWith("\r", StringComparison.Ordinal))
            {
                line = line[..^1];
            }

            WriteUtf8(buffer, "data: "u8);
            WriteUtf8(buffer, line);
            WriteNewLine(buffer);
            start = newline + 1;
        }
    }

    private static void WriteUtf8(ArrayBufferWriter<byte> buffer, ReadOnlySpan<byte> utf8) =>
        buffer.Write(utf8);

    private static void WriteUtf8(ArrayBufferWriter<byte> buffer, ReadOnlySpan<char> text)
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

    private static void WriteNewLine(ArrayBufferWriter<byte> buffer)
    {
        Span<byte> dest = buffer.GetSpan(1);
        dest[0] = (byte)'\n';
        buffer.Advance(1);
    }
}
