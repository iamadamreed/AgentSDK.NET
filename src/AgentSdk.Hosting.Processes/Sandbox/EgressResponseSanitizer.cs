using System.Buffers;
using System.Globalization;
using System.Text;
using AgentSdk.Abstractions.Security;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Sanitizes upstream HTTP responses in the egress credential-swap proxy by scrubbing injected
/// secrets and sensitive headers, streaming sanitized headers and body directly to the client.
/// </summary>
internal static class EgressResponseSanitizer
{
    private const string RedactedPlaceholder = "[REDACTED]";
    private const int StackallocSecretBytes = 256;
    private static ReadOnlySpan<byte> RedactedPlaceholderUtf8 => "[REDACTED]"u8;

    internal static string ScrubSecrets(string input, IReadOnlyList<string> secrets)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        string result = input;
        foreach (string secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret))
            {
                result = result.Replace(secret, RedactedPlaceholder, StringComparison.Ordinal);
            }
        }

        return SecretRedactor.Redact(result);
    }

    internal static async Task ForwardSanitizedResponseAsync(
        Stream upstream,
        Stream clientStream,
        int maxResponseBytes,
        List<string> secrets,
        CancellationToken ct)
    {
        using PooledBufferWriter rawBuffer = new(4096);
        int readLength = await ReadBoundedIntoAsync(upstream, rawBuffer, maxResponseBytes, ct).ConfigureAwait(false);
        ReadOnlyMemory<byte> raw = rawBuffer.WrittenMemory;

        int headerEnd = HttpProxyPrimitives.FindHeaderTerminatorEnd(raw.Span);
        if (headerEnd < 0 || readLength == 0)
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.BadGatewayResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        ReadOnlyMemory<byte> rawBody = raw[headerEnd..];
        using PooledBufferWriter responseHead = new(Math.Max(256, headerEnd + 64));
        if (!TryBuildSanitizedResponseHeaders(raw.Span[..headerEnd], secrets, responseHead, out bool isChunked, out bool isTextBody))
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.BadGatewayResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        using PooledBufferWriter? decodedChunked = isChunked ? new PooledBufferWriter(Math.Max(1, rawBody.Length)) : null;
        ReadOnlyMemory<byte> body = rawBody;
        if (decodedChunked is not null)
        {
            DecodeChunkedBody(rawBody.Span, decodedChunked);
            body = decodedChunked.WrittenMemory;
        }

        ReadOnlyMemory<byte> sanitizedBody = SanitizeBodyBytes(body, secrets, isTextBody);

        AppendResponseHeadTrailer(responseHead, sanitizedBody.Length);
        await clientStream.WriteAsync(responseHead.WrittenMemory, ct).ConfigureAwait(false);

        if (!sanitizedBody.IsEmpty)
        {
            await clientStream.WriteAsync(sanitizedBody, ct).ConfigureAwait(false);
        }

        await clientStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void AppendResponseHeadTrailer(PooledBufferWriter output, int contentLength)
    {
        output.Write("Content-Length: "u8);
        Span<byte> numBuf = output.GetSpan(16);
        if (contentLength.TryFormat(numBuf, out int written, provider: CultureInfo.InvariantCulture))
        {
            output.Advance(written);
        }

        output.Write("\r\nConnection: close\r\n\r\n"u8);
    }

    private static bool TryBuildSanitizedResponseHeaders(
        ReadOnlySpan<byte> headerSpan,
        List<string> secrets,
        PooledBufferWriter output,
        out bool isChunked,
        out bool isTextBody)
    {
        isChunked = false;
        isTextBody = true;

        int firstLineEnd = HttpProxyPrimitives.FindCrlf(headerSpan);
        ReadOnlySpan<byte> statusLineBytes = firstLineEnd >= 0 ? headerSpan[..firstLineEnd] : headerSpan;
        if (statusLineBytes.IsEmpty)
        {
            return false;
        }

        WriteUtf8(output, ScrubSecrets(Encoding.Latin1.GetString(statusLineBytes), secrets));
        output.Write("\r\n"u8);

        ReadOnlySpan<byte> remaining = firstLineEnd >= 0 ? headerSpan[(firstLineEnd + 2)..] : ReadOnlySpan<byte>.Empty;
        while (!remaining.IsEmpty)
        {
            int lineEnd = HttpProxyPrimitives.FindCrlf(remaining);
            ReadOnlySpan<byte> line = lineEnd >= 0 ? remaining[..lineEnd] : remaining;
            remaining = lineEnd >= 0 ? remaining[(lineEnd + 2)..] : ReadOnlySpan<byte>.Empty;
            if (!line.IsEmpty)
            {
                WriteSanitizedHeaderLine(line, secrets, output, ref isChunked, ref isTextBody);
            }
        }

        return true;
    }

    private static void WriteSanitizedHeaderLine(
        ReadOnlySpan<byte> line,
        List<string> secrets,
        PooledBufferWriter output,
        ref bool isChunked,
        ref bool isTextBody)
    {
        int colon = line.IndexOf((byte)':');
        if (colon <= 0)
        {
            return;
        }

        ReadOnlySpan<byte> nameBytes = TrimAsciiSpaces(line[..colon]);
        ReadOnlySpan<byte> valueBytes = TrimAsciiSpaces(line[(colon + 1)..]);

        if (Ascii.EqualsIgnoreCase(nameBytes, "Transfer-Encoding"u8))
        {
            isChunked = AsciiContainsIgnoreCase(valueBytes, "chunked"u8);
            return;
        }

        if (Ascii.EqualsIgnoreCase(nameBytes, "Content-Length"u8)
            || Ascii.EqualsIgnoreCase(nameBytes, "Connection"u8))
        {
            return;
        }

        if (Ascii.EqualsIgnoreCase(nameBytes, "Content-Type"u8))
        {
            isTextBody = IsTextContentType(valueBytes);
        }

        output.Write(nameBytes);
        output.Write(": "u8);
        if (IsSensitiveResponseHeader(nameBytes))
        {
            output.Write(RedactedPlaceholderUtf8);
        }
        else
        {
            WriteUtf8(output, ScrubSecrets(Encoding.Latin1.GetString(valueBytes), secrets));
        }

        output.Write("\r\n"u8);
    }

    private static void WriteUtf8(PooledBufferWriter output, string value)
    {
        if (value.Length == 0)
        {
            return;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        Span<byte> dest = output.GetSpan(maxBytes);
        int written = Encoding.UTF8.GetBytes(value.AsSpan(), dest);
        output.Advance(written);
    }

    private static bool IsSensitiveResponseHeader(ReadOnlySpan<byte> name) =>
        Ascii.EqualsIgnoreCase(name, "Authorization"u8)
        || Ascii.EqualsIgnoreCase(name, "Proxy-Authorization"u8)
        || Ascii.EqualsIgnoreCase(name, "X-Api-Key"u8)
        || Ascii.EqualsIgnoreCase(name, "X-Auth-Token"u8);

    private static bool IsTextContentType(ReadOnlySpan<byte> contentType) =>
        (contentType.Length >= 5 && Ascii.EqualsIgnoreCase(contentType[..5], "text/"u8))
        || AsciiContainsIgnoreCase(contentType, "json"u8)
        || AsciiContainsIgnoreCase(contentType, "xml"u8)
        || AsciiContainsIgnoreCase(contentType, "x-www-form-urlencoded"u8);

    private static bool AsciiContainsIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty)
        {
            return true;
        }

        if (haystack.Length < needle.Length)
        {
            return false;
        }

        int limit = haystack.Length - needle.Length;
        for (int i = 0; i <= limit; i++)
        {
            if (Ascii.EqualsIgnoreCase(haystack.Slice(i, needle.Length), needle))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<byte> TrimAsciiSpaces(ReadOnlySpan<byte> span)
    {
        while (!span.IsEmpty && span[0] is (byte)' ' or (byte)'\t')
        {
            span = span[1..];
        }

        while (!span.IsEmpty && span[^1] is (byte)' ' or (byte)'\t')
        {
            span = span[..^1];
        }

        return span;
    }

    private static ReadOnlyMemory<byte> SanitizeBodyBytes(
        ReadOnlyMemory<byte> body,
        List<string> secrets,
        bool isTextBody)
    {
        if (body.IsEmpty)
        {
            return body;
        }

        if (isTextBody)
        {
            string text = Encoding.UTF8.GetString(body.Span);
            string scrubbed = ScrubSecrets(text, secrets);
            // Skip re-encoding unchanged response bodies.
            return ReferenceEquals(scrubbed, text) ? body : Encoding.UTF8.GetBytes(scrubbed);
        }

        return ReplaceRawSecrets(body, secrets);
    }

    private static ReadOnlyMemory<byte> ReplaceRawSecrets(ReadOnlyMemory<byte> body, List<string> secrets)
    {
        ReadOnlyMemory<byte> current = body;
        Span<byte> stackNeedle = stackalloc byte[StackallocSecretBytes];
        foreach (string secret in secrets)
        {
            if (string.IsNullOrEmpty(secret))
            {
                continue;
            }

            int maxBytes = Encoding.UTF8.GetMaxByteCount(secret.Length);
            byte[]? rented = maxBytes > StackallocSecretBytes ? ArrayPool<byte>.Shared.Rent(maxBytes) : null;
            try
            {
                Span<byte> needleBuf = rented is null ? stackNeedle : rented;
                int written = Encoding.UTF8.GetBytes(secret.AsSpan(), needleBuf);
                ReadOnlySpan<byte> needle = needleBuf[..written];
                if (current.Span.IndexOf(needle) >= 0)
                {
                    current = ReplaceAllBytes(current.Span, needle, RedactedPlaceholderUtf8);
                }
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        return current;
    }

    private static byte[] ReplaceAllBytes(ReadOnlySpan<byte> source, ReadOnlySpan<byte> needle, ReadOnlySpan<byte> replacement)
    {
        using PooledBufferWriter writer = new(Math.Max(1, source.Length));
        ReadOnlySpan<byte> remaining = source;
        while (true)
        {
            int idx = remaining.IndexOf(needle);
            if (idx < 0)
            {
                writer.Write(remaining);
                break;
            }

            writer.Write(remaining[..idx]);
            writer.Write(replacement);
            remaining = remaining[(idx + needle.Length)..];
        }

        return writer.WrittenMemory.ToArray();
    }

    private static void DecodeChunkedBody(ReadOnlySpan<byte> chunked, PooledBufferWriter output)
    {
        int offset = 0;

        while (offset < chunked.Length)
        {
            int lineEnd = HttpProxyPrimitives.FindCrlf(chunked[offset..]);
            if (lineEnd < 0)
            {
                break;
            }

            ReadOnlySpan<byte> sizeBytes = chunked.Slice(offset, lineEnd);
            int semi = sizeBytes.IndexOf((byte)';');
            if (semi >= 0)
            {
                sizeBytes = sizeBytes[..semi];
            }

            sizeBytes = TrimAsciiSpaces(sizeBytes);
            if (!int.TryParse(sizeBytes, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int chunkSize) || chunkSize < 0)
            {
                break;
            }

            offset += lineEnd + 2;
            if (chunkSize == 0 || offset + chunkSize > chunked.Length)
            {
                break;
            }

            output.Write(chunked.Slice(offset, chunkSize));
            offset += chunkSize + 2;
        }
    }

    private static async Task<int> ReadBoundedIntoAsync(
        Stream stream,
        PooledBufferWriter output,
        int maxBytes,
        CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (output.WrittenCount < maxBytes)
            {
                int remaining = Math.Min(buffer.Length, maxBytes - output.WrittenCount);
                int read = await stream.ReadAsync(buffer.AsMemory(0, remaining), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                output.Write(buffer.AsSpan(0, read));
            }

            return output.WrittenCount;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
