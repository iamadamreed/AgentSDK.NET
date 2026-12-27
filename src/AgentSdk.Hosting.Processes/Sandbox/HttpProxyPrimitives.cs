using System.Buffers;
using System.Net;
using System.Net.Sockets;
using AgentSdk.Abstractions.Security;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Shared HTTP proxy primitives: UTF-8 static responses, pooled header reading,
/// SIMD CRLF scanning, host normalization, and SSRF-checked DNS resolution.
/// </summary>
internal static class HttpProxyPrimitives
{
    internal const int MaxHeaderBytes = 16 * 1024;

    internal static ReadOnlyMemory<byte> OkConnectResponse { get; } =
        "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();

    internal static ReadOnlyMemory<byte> ForbiddenResponse { get; } =
        "HTTP/1.1 403 Forbidden\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    internal static ReadOnlyMemory<byte> BadRequestResponse { get; } =
        "HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    internal static ReadOnlyMemory<byte> BadGatewayResponse { get; } =
        "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray();

    internal static int FindHeaderTerminatorEnd(ReadOnlySpan<byte> data)
    {
        int idx = data.IndexOf("\r\n\r\n"u8);
        return idx >= 0 ? idx + 4 : -1;
    }

    internal static int FindCrlf(ReadOnlySpan<byte> data) =>
        data.IndexOf("\r\n"u8);

    internal static string NormalizeHost(string host)
    {
        string trimmed = host.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            trimmed = trimmed[1..^1];
        }

        return trimmed.TrimEnd('.');
    }

    internal static bool HasForbiddenHostChars(string value)
    {
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or ':')
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HasCrlf(string value) =>
        value.Contains('\r', StringComparison.Ordinal) || value.Contains('\n', StringComparison.Ordinal);

    internal static async Task<PooledHeaderBlock?> ReadHeaderBlockPooledAsync(
        Stream stream,
        TimeSpan timeout,
        int maxHeaderBytes = MaxHeaderBytes,
        CancellationToken ct = default)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(maxHeaderBytes);
        int totalRead = 0;
        try
        {
            while (totalRead < maxHeaderBytes)
            {
                int read = await stream.ReadAsync(
                    buffer.AsMemory(totalRead, maxHeaderBytes - totalRead),
                    timeoutCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                    return null;
                }

                totalRead += read;
                int terminatorEnd = FindHeaderTerminatorEnd(buffer.AsSpan(0, totalRead));
                if (terminatorEnd >= 0)
                {
                    return new PooledHeaderBlock(buffer, terminatorEnd, totalRead);
                }
            }

            ArrayPool<byte>.Shared.Return(buffer);
            return null;
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    internal static async Task<IPAddress?> ResolveAndCheckSsrfAsync(
        string host,
        bool allowLoopback,
        Func<string, CancellationToken, ValueTask<IPAddress[]>>? dnsResolver,
        CancellationToken ct)
    {
        bool includeLocalInterfaces = !allowLoopback;
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return SsrfAddressClassifier.IsBlockedAddress(literal, allowLoopback, includeLocalInterfaces)
                ? null
                : literal;
        }

        IPAddress[] addresses;
        try
        {
            addresses = dnsResolver is not null
                ? await dnsResolver(host, ct).ConfigureAwait(false)
                : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return null;
        }

        if (addresses.Length == 0)
        {
            return null;
        }

        // Reject if any resolved record points to a blocked range to prevent mixed-record rebinding.
        foreach (IPAddress address in addresses)
        {
            if (SsrfAddressClassifier.IsBlockedAddress(address, allowLoopback, includeLocalInterfaces))
            {
                return null;
            }
        }

        return addresses[0];
    }

    internal static ValueTask SendStaticAsync(Stream stream, ReadOnlyMemory<byte> response, CancellationToken ct) =>
        stream.WriteAsync(response, ct);

    internal static async Task TrySendStaticAsync(Stream stream, ReadOnlyMemory<byte> response, CancellationToken ct)
    {
        try
        {
            await stream.WriteAsync(response, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    internal readonly struct PooledHeaderBlock : IDisposable
    {
        private readonly byte[] _buffer;

        internal PooledHeaderBlock(byte[] buffer, int headerEnd, int totalRead)
        {
            _buffer = buffer;
            HeaderEnd = headerEnd;
            TotalRead = totalRead;
        }

        internal int HeaderEnd { get; }

        internal int TotalRead { get; }

        internal ReadOnlyMemory<byte> HeaderMemory => _buffer.AsMemory(0, HeaderEnd);

        internal ReadOnlySpan<byte> HeaderSpan => _buffer.AsSpan(0, HeaderEnd);

        internal ReadOnlyMemory<byte> TrailingMemory =>
            TotalRead > HeaderEnd ? _buffer.AsMemory(HeaderEnd, TotalRead - HeaderEnd) : ReadOnlyMemory<byte>.Empty;

        public void Dispose() => ArrayPool<byte>.Shared.Return(_buffer);
    }
}
