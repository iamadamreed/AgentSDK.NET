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

        string headerText = Encoding.Latin1.GetString(raw.Span[..headerEnd]);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.BadGatewayResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        ReadOnlyMemory<byte> rawBody = raw[headerEnd..];
        string sanitizedHeaders = BuildSanitizedResponseHeaders(lines, secrets, out bool isChunked, out bool isTextBody);

        using PooledBufferWriter? decodedChunked = isChunked ? new PooledBufferWriter(Math.Max(1, rawBody.Length)) : null;
        ReadOnlyMemory<byte> body = rawBody;
        if (decodedChunked is not null)
        {
            DecodeChunkedBody(rawBody.Span, decodedChunked);
            body = decodedChunked.WrittenMemory;
        }

        ReadOnlyMemory<byte> sanitizedBody = SanitizeBodyBytes(body, secrets, isTextBody);

        StringBuilder responseHead = new(sanitizedHeaders.Length + 64);
        responseHead.Append(sanitizedHeaders);
        responseHead.Append("Content-Length: ").Append(sanitizedBody.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        responseHead.Append("Connection: close\r\n\r\n");

        byte[] headBytes = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(responseHead.Length));
        try
        {
            int headByteCount = Encoding.UTF8.GetBytes(responseHead.ToString(), headBytes);
            await clientStream.WriteAsync(headBytes.AsMemory(0, headByteCount), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(headBytes);
        }

        if (!sanitizedBody.IsEmpty)
        {
            await clientStream.WriteAsync(sanitizedBody, ct).ConfigureAwait(false);
        }

        await clientStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string BuildSanitizedResponseHeaders(
        string[] lines,
        List<string> secrets,
        out bool isChunked,
        out bool isTextBody)
    {
        isChunked = false;
        isTextBody = true;
        StringBuilder sb = new();
        sb.Append(ScrubSecrets(lines[0], secrets)).Append("\r\n");

        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            string name = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();

            if (string.Equals(name, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                isChunked = value.Contains("chunked", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                isTextBody = IsTextContentType(value);
            }

            string scrubbedValue = ScrubResponseHeaderValue(name, value, secrets);
            sb.Append(name).Append(": ").Append(scrubbedValue).Append("\r\n");
        }

        return sb.ToString();
    }

    private static string ScrubResponseHeaderValue(string name, string value, List<string> secrets)
    {
        if (IsSensitiveResponseHeader(name))
        {
            return RedactedPlaceholder;
        }

        return ScrubSecrets(value, secrets);
    }

    private static bool IsSensitiveResponseHeader(string name) =>
        string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "X-Api-Key", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "X-Auth-Token", StringComparison.OrdinalIgnoreCase);

    private static bool IsTextContentType(string contentType) =>
        contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);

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
        foreach (string secret in secrets)
        {
            if (string.IsNullOrEmpty(secret))
            {
                continue;
            }

            byte[] needle = Encoding.UTF8.GetBytes(secret);
            if (current.Span.IndexOf(needle) >= 0)
            {
                current = ReplaceAllBytes(current.Span, needle, RedactedPlaceholderUtf8);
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

            string sizeText = Encoding.ASCII.GetString(sizeBytes);
            if (!int.TryParse(sizeText.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int chunkSize) || chunkSize < 0)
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
