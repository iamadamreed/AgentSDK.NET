using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentSdk.Abstractions.Security;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Zero-dependency host-side HTTP and <c>CONNECT</c> domain-allowlist proxy that blocks
/// non-public IP addresses (preventing SSRF and DNS rebinding) and relays allowed traffic
/// directly to the validated <see cref="IPAddress"/>.
/// </summary>
public sealed class HttpConnectAllowlistProxy : IAsyncDisposable
{
    private static readonly TimeSpan s_headerReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly SearchValues<char> s_slashChars = SearchValues.Create("/\\");
    private const int ConnectTimeoutSeconds = 15;
    private const int RelayBufferSize = 16 * 1024;
    private const int StackallocHostCharLimit = 256;

    private readonly LoopbackSocketServer _server;
    private readonly FrozenSet<string> _exactHosts;
    private readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> _exactHostsLookup;
    private readonly string[] _wildcardSuffixes;
    private readonly HashSet<int>? _allowedDestinationPorts;
    private readonly TimeSpan? _idleTunnelTimeout;

    private HttpConnectAllowlistProxy(
        bool useUnixSocket,
        string? unixSocketPath,
        FrozenSet<string> exactHosts,
        string[] wildcardSuffixes,
        HashSet<int>? allowedDestinationPorts,
        TimeSpan? idleTunnelTimeout)
    {
        _exactHosts = exactHosts;
        _exactHostsLookup = exactHosts.GetAlternateLookup<ReadOnlySpan<char>>();
        _wildcardSuffixes = wildcardSuffixes;
        _allowedDestinationPorts = allowedDestinationPorts;
        _idleTunnelTimeout = idleTunnelTimeout;
        _server = useUnixSocket
            ? LoopbackSocketServer.StartUnixSocket(unixSocketPath, "agentsdk-proxy", HandleClientAsync)
            : LoopbackSocketServer.StartTcpLoopback(HandleClientAsync);
    }

    /// <summary>Gets the HTTP proxy URI for clients connecting over TCP loopback or the Unix socket endpoint.</summary>
    public Uri ProxyUri => _server.ProxyUri;

    /// <summary>Gets the Unix domain socket path when started in Unix socket mode; otherwise <see langword="null"/>.</summary>
    public string? UnixSocketPath => _server.UnixSocketPath;

    /// <summary>Gets the bound TCP loopback port when started in TCP mode; otherwise <c>0</c>.</summary>
    public int Port => _server.Port;

    /// <summary>
    /// Starts a new <see cref="HttpConnectAllowlistProxy"/> enforcing <paramref name="allowedEgressHosts"/>.
    /// </summary>
    /// <param name="allowedEgressHosts">
    /// Allowed target hostnames as exact names or <c>*.suffix</c> wildcard patterns. Bare <c>*</c> is rejected.
    /// </param>
    /// <param name="useUnixSocket">When <see langword="true"/>, listens on a Unix domain socket instead of TCP loopback.</param>
    /// <param name="unixSocketPath">Optional explicit Unix socket path when <paramref name="useUnixSocket"/> is <see langword="true"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The running proxy instance.</returns>
    public static Task<HttpConnectAllowlistProxy> StartAsync(
        IReadOnlyList<string> allowedEgressHosts,
        bool useUnixSocket,
        string? unixSocketPath,
        CancellationToken ct) =>
        StartAsync(
            allowedEgressHosts,
            useUnixSocket,
            unixSocketPath,
            allowedDestinationPorts: null,
            idleTunnelTimeout: null,
            ct);

    /// <summary>
    /// Starts a new <see cref="HttpConnectAllowlistProxy"/> enforcing <paramref name="allowedEgressHosts"/>,
    /// optional pinned destination ports, and an optional idle tunnel timeout.
    /// </summary>
    /// <param name="allowedEgressHosts">
    /// Allowed target hostnames as exact names or <c>*.suffix</c> wildcard patterns. Bare <c>*</c> is rejected.
    /// </param>
    /// <param name="useUnixSocket">When <see langword="true"/>, listens on a Unix domain socket instead of TCP loopback.</param>
    /// <param name="unixSocketPath">Optional explicit Unix socket path when <paramref name="useUnixSocket"/> is <see langword="true"/>.</param>
    /// <param name="allowedDestinationPorts">
    /// Optional set of pinned destination TCP ports allowed through the proxy. When <see langword="null"/>, any valid port is permitted.
    /// </param>
    /// <param name="idleTunnelTimeout">
    /// Optional sliding idle timeout applied when relaying tunnel bytes. Must be positive when specified.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The running proxy instance.</returns>
    public static Task<HttpConnectAllowlistProxy> StartAsync(
        IReadOnlyList<string> allowedEgressHosts,
        bool useUnixSocket = false,
        string? unixSocketPath = null,
        IReadOnlySet<int>? allowedDestinationPorts = null,
        TimeSpan? idleTunnelTimeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(allowedEgressHosts);
        if (idleTunnelTimeout.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(idleTunnelTimeout.Value, TimeSpan.Zero, nameof(idleTunnelTimeout));
        }

        ct.ThrowIfCancellationRequested();

        (FrozenSet<string> exactHosts, string[] wildcardSuffixes) = ParseAllowlist(allowedEgressHosts);
        HashSet<int>? pinnedPorts = allowedDestinationPorts is null ? null : [.. allowedDestinationPorts];

        return Task.FromResult(new HttpConnectAllowlistProxy(
            useUnixSocket,
            unixSocketPath,
            exactHosts,
            wildcardSuffixes,
            pinnedPorts,
            idleTunnelTimeout));
    }

    /// <summary>Stops accepting connections, closes the listener, and removes any temporary Unix socket file.</summary>
    public ValueTask DisposeAsync() => _server.DisposeAsync();

    internal static bool IsBlockedAddress(IPAddress address) =>
        SsrfAddressClassifier.IsBlockedAddress(address, allowLoopback: false, includeLocalInterfaces: true);

    internal bool IsHostAllowed(string host) => IsHostAllowed(host.AsSpan());

    internal bool IsHostAllowed(ReadOnlySpan<char> host)
    {
        ReadOnlySpan<char> normalized = NormalizeTargetHostSpan(host);
        if (normalized.IsEmpty)
        {
            return false;
        }

        if (_exactHostsLookup.Contains(normalized))
        {
            return true;
        }

        foreach (string suffix in _wildcardSuffixes)
        {
            if (normalized.Equals(suffix.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (normalized.Length > suffix.Length + 1
                && normalized[normalized.Length - suffix.Length - 1] == '.'
                && normalized.EndsWith(suffix.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsPortAllowed(int port) =>
        port is > 0 and <= 65535
        && (_allowedDestinationPorts is null || _allowedDestinationPorts.Contains(port));

    private static (FrozenSet<string> Exact, string[] Wildcard) ParseAllowlist(IReadOnlyList<string> allowedEgressHosts)
    {
        List<string> exact = [];
        List<string> wildcard = [];

        foreach (string raw in allowedEgressHosts)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string entry = raw.Trim().TrimEnd('.');
            if (entry.Length == 0 || string.Equals(entry, "*", StringComparison.Ordinal))
            {
                throw new ArgumentException("Bare wildcard '*' is not permitted in allowed egress hosts.", nameof(allowedEgressHosts));
            }

            if (entry.Length >= 2 && entry[0] == '[' && entry[^1] == ']')
            {
                entry = entry[1..^1];
            }

            if (IPAddress.TryParse(entry, out _))
            {
                exact.Add(entry);
                continue;
            }

            if (HttpProxyPrimitives.HasForbiddenHostChars(entry))
            {
                throw new ArgumentException($"Invalid egress host pattern '{raw}'.", nameof(allowedEgressHosts));
            }

            if (entry.StartsWith("*.", StringComparison.Ordinal))
            {
                string suffix = entry[2..];
                if (suffix.Length == 0 || suffix.Contains('*', StringComparison.Ordinal))
                {
                    throw new ArgumentException($"Invalid wildcard egress host pattern '{raw}'.", nameof(allowedEgressHosts));
                }

                wildcard.Add(suffix);
                continue;
            }

            if (entry.Contains('*', StringComparison.Ordinal))
            {
                throw new ArgumentException($"Wildcards are only supported as a leading '*.' prefix: '{raw}'.", nameof(allowedEgressHosts));
            }

            exact.Add(entry);
        }

        return (exact.ToFrozenSet(StringComparer.OrdinalIgnoreCase), [.. wildcard]);
    }

    private static ReadOnlySpan<char> NormalizeTargetHostSpan(ReadOnlySpan<char> host)
    {
        ReadOnlySpan<char> trimmed = host.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            trimmed = trimmed[1..^1];
        }

        trimmed = trimmed.TrimEnd('.');
        if (trimmed.IsEmpty || trimmed.IndexOfAny(s_slashChars) >= 0)
        {
            return ReadOnlySpan<char>.Empty;
        }

        foreach (char c in trimmed)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return ReadOnlySpan<char>.Empty;
            }
        }

        return trimmed;
    }

    private static string NormalizeTargetHost(string host)
    {
        ReadOnlySpan<char> normalized = NormalizeTargetHostSpan(host.AsSpan());
        return normalized.IsEmpty ? string.Empty : (normalized.Length == host.Length ? host : normalized.ToString());
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                NetworkStream clientStream = new(client, ownsSocket: false);
                await using (clientStream.ConfigureAwait(false))
                {
                    HttpProxyPrimitives.PooledHeaderBlock? block = await HttpProxyPrimitives
                        .ReadHeaderBlockPooledAsync(clientStream, s_headerReadTimeout, ct: ct)
                        .ConfigureAwait(false);
                    if (block is null)
                    {
                        return;
                    }

                    using HttpProxyPrimitives.PooledHeaderBlock ownedBlock = block.Value;
                    await ProcessRequestAsync(clientStream, ownedBlock, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
            {
            }
        }
    }

    private async Task ProcessRequestAsync(
        NetworkStream clientStream,
        HttpProxyPrimitives.PooledHeaderBlock block,
        CancellationToken ct)
    {
        if (!TryParseRequestLine(block.HeaderSpan, out bool isConnect, out string? target, out string? plainHost, out int plainPort))
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.BadRequestResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        if (isConnect)
        {
            await HandleConnectAsync(clientStream, target!, block.TrailingMemory, ct).ConfigureAwait(false);
            return;
        }

        if (plainHost is null)
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.ForbiddenResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        await HandlePlainHttpAsync(clientStream, plainHost, plainPort, block.HeaderMemory, block.TrailingMemory, ct)
            .ConfigureAwait(false);
    }

    private bool TryParseRequestLine(
        ReadOnlySpan<byte> headerSpan,
        out bool isConnect,
        out string? connectTarget,
        out string? plainHost,
        out int plainPort)
    {
        isConnect = false;
        connectTarget = null;
        plainHost = null;
        plainPort = 0;

        int lineEnd = HttpProxyPrimitives.FindCrlf(headerSpan);
        ReadOnlySpan<byte> requestLine = lineEnd >= 0 ? headerSpan[..lineEnd] : headerSpan;
        requestLine = TrimAsciiSpaces(requestLine);

        int firstSpace = requestLine.IndexOf((byte)' ');
        if (firstSpace <= 0)
        {
            return false;
        }

        ReadOnlySpan<byte> methodBytes = requestLine[..firstSpace];
        ReadOnlySpan<byte> rest = TrimAsciiSpacesStart(requestLine[(firstSpace + 1)..]);
        int secondSpace = rest.IndexOf((byte)' ');
        if (secondSpace <= 0)
        {
            return false;
        }

        ReadOnlySpan<byte> targetBytes = rest[..secondSpace];
        ReadOnlySpan<byte> versionBytes = TrimAsciiSpaces(rest[(secondSpace + 1)..]);
        if (versionBytes.IsEmpty)
        {
            return false;
        }

        if (Ascii.EqualsIgnoreCase(methodBytes, "CONNECT"u8))
        {
            isConnect = true;
            connectTarget = Encoding.ASCII.GetString(targetBytes);
            return true;
        }

        if (TryExtractPlainHttpHostPort(targetBytes, headerSpan, out plainHost, out plainPort))
        {
            return true;
        }

        plainHost = null;
        plainPort = 0;
        return true;
    }

    private async Task HandleConnectAsync(
        NetworkStream clientStream,
        string target,
        ReadOnlyMemory<byte> trailingBytes,
        CancellationToken ct)
    {
        if (!TryParseHostPort(target.AsSpan(), defaultPort: 0, out ReadOnlySpan<char> hostSpan, out int port) || port <= 0)
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.BadRequestResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        if (!IsPortAllowed(port))
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.ForbiddenResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        if (!IsHostAllowed(hostSpan))
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.ForbiddenResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        string host = NormalizeTargetHostSpan(hostSpan).ToString();
        IPAddress? resolved = await HttpProxyPrimitives
            .ResolveAndCheckSsrfAsync(host, allowLoopback: false, dnsResolver: null, ct)
            .ConfigureAwait(false);
        if (resolved is null)
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.ForbiddenResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        using Socket? upstream = await TryConnectUpstreamAsync(resolved, port, ct).ConfigureAwait(false);
        if (upstream is null)
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.BadGatewayResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        NetworkStream upstreamStream = new(upstream, ownsSocket: false);
        await using (upstreamStream.ConfigureAwait(false))
        {
            await clientStream.WriteAsync(HttpProxyPrimitives.OkConnectResponse, ct).ConfigureAwait(false);
            if (!trailingBytes.IsEmpty)
            {
                await upstreamStream.WriteAsync(trailingBytes, ct).ConfigureAwait(false);
            }

            await RelayBidirectionallyAsync(clientStream, upstreamStream, ct).ConfigureAwait(false);
        }
    }

    private async Task HandlePlainHttpAsync(
        NetworkStream clientStream,
        string host,
        int port,
        ReadOnlyMemory<byte> headerBytes,
        ReadOnlyMemory<byte> trailingBytes,
        CancellationToken ct)
    {
        if (!IsPortAllowed(port))
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.ForbiddenResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        IPAddress? resolved = await AuthorizeAndResolveAsync(host, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.ForbiddenResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        using Socket? upstream = await TryConnectUpstreamAsync(resolved, port, ct).ConfigureAwait(false);
        if (upstream is null)
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.BadGatewayResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        NetworkStream upstreamStream = new(upstream, ownsSocket: false);
        await using (upstreamStream.ConfigureAwait(false))
        {
            await upstreamStream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
            if (!trailingBytes.IsEmpty)
            {
                await upstreamStream.WriteAsync(trailingBytes, ct).ConfigureAwait(false);
            }

            await RelayBidirectionallyAsync(clientStream, upstreamStream, ct).ConfigureAwait(false);
        }
    }

    private async Task<IPAddress?> AuthorizeAndResolveAsync(string host, CancellationToken ct)
    {
        if (!IsHostAllowed(host))
        {
            return null;
        }

        string normalized = NormalizeTargetHost(host);
        return await HttpProxyPrimitives
            .ResolveAndCheckSsrfAsync(normalized, allowLoopback: false, dnsResolver: null, ct)
            .ConfigureAwait(false);
    }

    private static async Task<Socket?> TryConnectUpstreamAsync(IPAddress address, int port, CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(ConnectTimeoutSeconds));

        Socket upstream = new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await upstream.ConnectAsync(new IPEndPoint(address, port), timeoutCts.Token).ConfigureAwait(false);
            return upstream;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            upstream.Dispose();
            return null;
        }
    }

    private async Task RelayBidirectionallyAsync(
        NetworkStream clientStream,
        NetworkStream upstreamStream,
        CancellationToken ct)
    {
        using CancellationTokenSource relayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        TimeSpan? idleTimeout = _idleTunnelTimeout;
        IdleTimerState? timerState = null;
        if (idleTimeout.HasValue)
        {
            relayCts.CancelAfter(idleTimeout.Value);
            timerState = new IdleTimerState(idleTimeout.Value);
        }

        Task clientToUpstream = CopyWithIdleTimeoutAsync(clientStream, upstreamStream, relayCts, timerState);
        Task upstreamToClient = CopyWithIdleTimeoutAsync(upstreamStream, clientStream, relayCts, timerState);

        await Task.WhenAny(clientToUpstream, upstreamToClient).ConfigureAwait(false);
        await relayCts.CancelAsync().ConfigureAwait(false);

        try
        {
            await Task.WhenAll(clientToUpstream, upstreamToClient).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    private sealed class IdleTimerState
    {
        public readonly TimeSpan Timeout;
        public readonly long ThrottleMs;
        public long LastResetTickMs;

        public IdleTimerState(TimeSpan timeout)
        {
            Timeout = timeout;
            ThrottleMs = Math.Max(100L, (long)timeout.TotalMilliseconds / 4);
            LastResetTickMs = Environment.TickCount64;
        }
    }

    private static async Task CopyWithIdleTimeoutAsync(
        Stream source,
        Stream destination,
        CancellationTokenSource relayCts,
        IdleTimerState? timerState)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(RelayBufferSize);
        try
        {
            CancellationToken ct = relayCts.Token;
            while (true)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, RelayBufferSize), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                if (timerState is not null)
                {
                    TryResetIdleTimer(relayCts, timerState);
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                if (timerState is not null)
                {
                    TryResetIdleTimer(relayCts, timerState);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void TryResetIdleTimer(CancellationTokenSource cts, IdleTimerState timerState)
    {
        long now = Environment.TickCount64;
        long last = Volatile.Read(ref timerState.LastResetTickMs);
        if (now - last < timerState.ThrottleMs)
        {
            return;
        }

        Volatile.Write(ref timerState.LastResetTickMs, now);
        try
        {
            if (!cts.IsCancellationRequested)
            {
                cts.CancelAfter(timerState.Timeout);
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool TryExtractPlainHttpHostPort(ReadOnlySpan<byte> targetBytes, ReadOnlySpan<byte> headerSpan, out string? host, out int port)
    {
        host = null;
        port = 80;

        if (targetBytes.IndexOf("://"u8) >= 0)
        {
            string target = Encoding.ASCII.GetString(targetBytes);
            if (Uri.TryCreate(target, UriKind.Absolute, out Uri? absoluteUri)
                && !string.IsNullOrEmpty(absoluteUri.Host))
            {
                host = absoluteUri.Host;
                port = absoluteUri.IsDefaultPort ? 80 : absoluteUri.Port;
                return port is > 0 and <= 65535;
            }
        }

        ReadOnlySpan<byte> remaining = headerSpan;
        while (!remaining.IsEmpty)
        {
            int crlf = HttpProxyPrimitives.FindCrlf(remaining);
            ReadOnlySpan<byte> line = crlf >= 0 ? remaining[..crlf] : remaining;
            remaining = crlf >= 0 ? remaining[(crlf + 2)..] : ReadOnlySpan<byte>.Empty;

            if (line.Length >= 5 && Ascii.EqualsIgnoreCase(line[..5], "Host:"u8))
            {
                ReadOnlySpan<byte> valueBytes = TrimAsciiSpaces(line[5..]);
                return TryExtractHostFromBytes(valueBytes, defaultPort: 80, out host, out port);
            }
        }

        return false;
    }

    private bool TryExtractHostFromBytes(ReadOnlySpan<byte> valueBytes, int defaultPort, out string? host, out int port)
    {
        host = null;
        port = defaultPort;

        if (valueBytes.IsEmpty)
        {
            return false;
        }

        char[]? rented = valueBytes.Length > StackallocHostCharLimit ? ArrayPool<char>.Shared.Rent(valueBytes.Length) : null;
        try
        {
            Span<char> chars = rented is null ? stackalloc char[StackallocHostCharLimit] : rented;
            int charCount = Encoding.ASCII.GetChars(valueBytes, chars);
            ReadOnlySpan<char> authority = chars[..charCount];
            if (!TryParseHostPort(authority, defaultPort, out ReadOnlySpan<char> hostSpan, out port))
            {
                return false;
            }

            if (!IsHostAllowed(hostSpan))
            {
                return false;
            }

            host = NormalizeTargetHostSpan(hostSpan).ToString();
            return true;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    private static bool TryParseHostPort(ReadOnlySpan<char> authority, int defaultPort, out ReadOnlySpan<char> host, out int port)
    {
        host = ReadOnlySpan<char>.Empty;
        port = defaultPort;

        ReadOnlySpan<char> trimmed = authority.Trim();
        if (trimmed.IsEmpty)
        {
            return false;
        }

        if (trimmed[0] == '[')
        {
            int closeBracket = trimmed.IndexOf(']');
            if (closeBracket < 0)
            {
                return false;
            }

            host = trimmed[1..closeBracket];
            ReadOnlySpan<char> remainder = trimmed[(closeBracket + 1)..];
            if (remainder.IsEmpty)
            {
                return defaultPort > 0;
            }

            return remainder[0] == ':'
                && int.TryParse(remainder[1..], NumberStyles.None, CultureInfo.InvariantCulture, out port)
                && port is > 0 and <= 65535;
        }

        int colonIndex = trimmed.LastIndexOf(':');
        if (colonIndex < 0)
        {
            host = trimmed;
            return defaultPort > 0;
        }

        if (trimmed.IndexOf(':') != colonIndex)
        {
            return false;
        }

        host = trimmed[..colonIndex];
        return !host.IsEmpty
            && int.TryParse(trimmed[(colonIndex + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is > 0 and <= 65535;
    }

    private static ReadOnlySpan<byte> TrimAsciiSpaces(ReadOnlySpan<byte> span)
    {
        span = TrimAsciiSpacesStart(span);
        while (!span.IsEmpty && span[^1] is (byte)' ' or (byte)'\t')
        {
            span = span[..^1];
        }

        return span;
    }

    private static ReadOnlySpan<byte> TrimAsciiSpacesStart(ReadOnlySpan<byte> span)
    {
        while (!span.IsEmpty && span[0] is (byte)' ' or (byte)'\t')
        {
            span = span[1..];
        }

        return span;
    }
}
