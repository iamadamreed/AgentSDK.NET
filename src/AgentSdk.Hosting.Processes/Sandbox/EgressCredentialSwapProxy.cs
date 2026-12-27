using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Security;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Harness-agnostic loopback HTTP credential-swap proxy that replaces opaque placeholder tokens
/// with host-held credentials strictly when an outbound request matches an allowlisted
/// <c>(host, port, scheme)</c> tuple and passes SSRF validation.
/// </summary>
public sealed class EgressCredentialSwapProxy : IAsyncDisposable
{
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const int StackallocSecretBytes = 256;
    private static readonly TimeSpan s_ioTimeout = TimeSpan.FromSeconds(15);

    private readonly LoopbackSocketServer _server;
    private readonly ParsedRule[] _rules;
    private readonly ICredentialResolver? _credentialResolver;
    private readonly Func<string, CancellationToken, ValueTask<string?>>? _secretLookup;
    private readonly string _allowedScheme;
    private readonly int _allowedPort;
    private readonly bool _allowLoopback;
    private readonly Func<string, CancellationToken, ValueTask<IPAddress[]>>? _dnsResolver;

    private EgressCredentialSwapProxy(
        ParsedRule[] rules,
        ICredentialResolver? credentialResolver,
        Func<string, CancellationToken, ValueTask<string?>>? secretLookup,
        string allowedScheme,
        int allowedPort,
        bool allowLoopback,
        Func<string, CancellationToken, ValueTask<IPAddress[]>>? dnsResolver)
    {
        _rules = rules;
        _credentialResolver = credentialResolver;
        _secretLookup = secretLookup;
        _allowedScheme = allowedScheme;
        _allowedPort = allowedPort;
        _allowLoopback = allowLoopback;
        _dnsResolver = dnsResolver;
        _server = LoopbackSocketServer.StartTcpLoopback(HandleClientAsync);
    }

    /// <summary>Gets the loopback HTTP proxy URI clients connect to.</summary>
    public Uri ProxyUri => _server.ProxyUri;

    /// <summary>Gets the bound TCP loopback port.</summary>
    public int Port => _server.Port;

    /// <summary>
    /// Starts a new <see cref="EgressCredentialSwapProxy"/> enforcing <paramref name="rules"/>
    /// with fail-closed exact <c>(host, port, scheme)</c> matching and SSRF validation.
    /// </summary>
    /// <param name="rules">Credential-swap rules permitted to receive injected host secrets.</param>
    /// <param name="credentialResolver">Optional host credential resolver invoked by logical <c>CredentialRef</c>.</param>
    /// <param name="secretLookup">Optional delegate resolving secrets when <paramref name="credentialResolver"/> is not supplied.</param>
    /// <param name="allowedPort">Optional pinned destination TCP port; defaults to <c>443</c> for <c>https</c> and <c>80</c> for <c>http</c>.</param>
    /// <param name="allowedScheme">Required outbound URL scheme (<c>"https"</c> or <c>"http"</c>). Defaults to <c>"https"</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The running proxy instance.</returns>
    public static Task<EgressCredentialSwapProxy> StartAsync(
        IReadOnlyList<EgressCredentialSwapRule> rules,
        ICredentialResolver? credentialResolver = null,
        Func<string, CancellationToken, ValueTask<string?>>? secretLookup = null,
        int? allowedPort = null,
        string allowedScheme = "https",
        CancellationToken ct = default) =>
        StartCoreAsync(
            rules,
            credentialResolver,
            secretLookup,
            allowedPort,
            allowedScheme,
            allowLoopback: false,
            dnsResolver: null,
            ct);

    internal static Task<EgressCredentialSwapProxy> StartForTestingAsync(
        IReadOnlyList<EgressCredentialSwapRule> rules,
        ICredentialResolver? credentialResolver,
        Func<string, CancellationToken, ValueTask<string?>>? secretLookup,
        int? allowedPort,
        string allowedScheme,
        bool allowLoopback,
        Func<string, CancellationToken, ValueTask<IPAddress[]>>? dnsResolver,
        CancellationToken ct = default) =>
        StartCoreAsync(
            rules,
            credentialResolver,
            secretLookup,
            allowedPort,
            allowedScheme,
            allowLoopback,
            dnsResolver,
            ct);

    /// <summary>Stops accepting connections and releases the loopback listener socket.</summary>
    public ValueTask DisposeAsync() => _server.DisposeAsync();

    internal static string ScrubSecrets(string input, IReadOnlyList<string> secrets) =>
        EgressResponseSanitizer.ScrubSecrets(input, secrets);

    private static Task<EgressCredentialSwapProxy> StartCoreAsync(
        IReadOnlyList<EgressCredentialSwapRule> rules,
        ICredentialResolver? credentialResolver,
        Func<string, CancellationToken, ValueTask<string?>>? secretLookup,
        int? allowedPort,
        string allowedScheme,
        bool allowLoopback,
        Func<string, CancellationToken, ValueTask<IPAddress[]>>? dnsResolver,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ct.ThrowIfCancellationRequested();

        string normalizedScheme = ValidateScheme(allowedScheme);
        int effectivePort = allowedPort ?? (string.Equals(normalizedScheme, "https", StringComparison.Ordinal) ? 443 : 80);
        if (effectivePort is <= 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(allowedPort), allowedPort, "Port must be between 1 and 65535.");
        }

        ParsedRule[] parsedRules = ParseRules(rules);
        return Task.FromResult(new EgressCredentialSwapProxy(
            parsedRules,
            credentialResolver,
            secretLookup,
            normalizedScheme,
            effectivePort,
            allowLoopback,
            dnsResolver));
    }

    private static string ValidateScheme(string allowedScheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(allowedScheme);
        string normalized = allowedScheme.Trim();
        if (!string.Equals(normalized, "https", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(normalized, "http", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Allowed scheme must be 'https' or 'http'.", nameof(allowedScheme));
        }

        return string.Equals(normalized, "https", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
    }

    private static ParsedRule[] ParseRules(IReadOnlyList<EgressCredentialSwapRule> rules)
    {
        List<ParsedRule> parsed = new(rules.Count);
        HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach (EgressCredentialSwapRule rule in rules)
        {
            string? error = ValidateRule(rule);
            if (error is not null)
            {
                throw new ArgumentException(error, nameof(rules));
            }

            string host = HttpProxyPrimitives.NormalizeHost(rule.AllowedHost);
            string dedupKey = $"{host}\n{rule.HeaderName.Trim()}";
            if (!seenKeys.Add(dedupKey))
            {
                throw new ArgumentException($"Duplicate credential-swap rule for host '{host}' and header '{rule.HeaderName}'.", nameof(rules));
            }

            string expectedHeaderValue = (rule.HeaderPrefix ?? string.Empty) + rule.PlaceholderToken;
            parsed.Add(new ParsedRule(
                host,
                rule.HeaderName.Trim(),
                Encoding.UTF8.GetBytes(expectedHeaderValue),
                rule.CredentialRef,
                rule.HeaderPrefix ?? string.Empty));
        }

        return [.. parsed];
    }

    private static string? ValidateRule(EgressCredentialSwapRule? rule)
    {
        if (rule is null)
        {
            return "Credential-swap rules must not contain null entries.";
        }

        if (string.IsNullOrWhiteSpace(rule.AllowedHost)
            || rule.AllowedHost.Contains('*', StringComparison.Ordinal)
            || HttpProxyPrimitives.HasForbiddenHostChars(rule.AllowedHost.Trim()))
        {
            return $"Invalid exact AllowedHost '{rule.AllowedHost}'.";
        }

        if (string.IsNullOrWhiteSpace(rule.HeaderName) || HasForbiddenHeaderNameChars(rule.HeaderName))
        {
            return $"Invalid HeaderName '{rule.HeaderName}'.";
        }

        if (string.IsNullOrWhiteSpace(rule.PlaceholderToken) || HttpProxyPrimitives.HasCrlf(rule.PlaceholderToken))
        {
            return "PlaceholderToken must be non-empty and must not contain CR/LF.";
        }

        if (string.IsNullOrWhiteSpace(rule.CredentialRef))
        {
            return "CredentialRef must be non-empty.";
        }

        if (rule.HeaderPrefix is not null && HttpProxyPrimitives.HasCrlf(rule.HeaderPrefix))
        {
            return "HeaderPrefix must not contain CR/LF.";
        }

        return null;
    }

    private static bool HasForbiddenHeaderNameChars(string value)
    {
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c == ':')
            {
                return true;
            }
        }

        return false;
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
                    ParsedRequest? request = await ReadRequestAsync(clientStream, ct).ConfigureAwait(false);
                    if (request is null)
                    {
                        await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.BadRequestResponse, ct)
                            .ConfigureAwait(false);
                        return;
                    }

                    await ProcessRequestAsync(clientStream, request, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException)
            {
            }
        }
    }

    private async Task ProcessRequestAsync(NetworkStream clientStream, ParsedRequest request, CancellationToken ct)
    {
        if (string.Equals(request.Method, "CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.ForbiddenResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        if (!TryValidateTarget(request, out Uri? targetUri, out string normalizedHost))
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.ForbiddenResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        List<ParsedRule> hostRules = MatchExactRules(normalizedHost);
        if (hostRules.Count == 0)
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.ForbiddenResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        IPAddress? resolved = await HttpProxyPrimitives
            .ResolveAndCheckSsrfAsync(normalizedHost, _allowLoopback, _dnsResolver, ct)
            .ConfigureAwait(false);
        if (resolved is null)
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.ForbiddenResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        (Dictionary<string, string>? swappedHeaders, List<string> resolvedSecrets) =
            await ValidateAndResolveSecretsAsync(request.Headers, hostRules, ct).ConfigureAwait(false);
        if (swappedHeaders is null)
        {
            await HttpProxyPrimitives.SendStaticAsync(clientStream, HttpProxyPrimitives.ForbiddenResponse, ct)
                .ConfigureAwait(false);
            return;
        }

        await ForwardAndScrubAsync(clientStream, request, targetUri!, normalizedHost, resolved, swappedHeaders, resolvedSecrets, ct)
            .ConfigureAwait(false);
    }

    private bool TryValidateTarget(ParsedRequest request, out Uri? targetUri, out string normalizedHost)
    {
        targetUri = null;
        normalizedHost = string.Empty;

        if (!Uri.TryCreate(request.Target, UriKind.Absolute, out Uri? parsed)
            || !string.IsNullOrEmpty(parsed.UserInfo))
        {
            return false;
        }

        if (!string.Equals(parsed.Scheme, _allowedScheme, StringComparison.OrdinalIgnoreCase) || parsed.Port != _allowedPort)
        {
            return false;
        }

        normalizedHost = HttpProxyPrimitives.NormalizeHost(parsed.Host);
        if (normalizedHost.Length == 0 || !ValidateHostHeader(request.Headers, normalizedHost, parsed.Port))
        {
            return false;
        }

        targetUri = parsed;
        return true;
    }

    private static bool ValidateHostHeader(List<KeyValuePair<string, string>> headers, string targetHost, int targetPort)
    {
        foreach (KeyValuePair<string, string> header in headers)
        {
            if (!string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string value = header.Value.Trim();
            int colon = value.LastIndexOf(':');
            string hostPart = colon > 0 && !value.EndsWith(']') ? value[..colon] : value;
            if (!string.Equals(HttpProxyPrimitives.NormalizeHost(hostPart), targetHost, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (colon > 0 && !value.EndsWith(']'))
            {
                if (!int.TryParse(value[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int port)
                    || port != targetPort)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private List<ParsedRule> MatchExactRules(string normalizedHost)
    {
        List<ParsedRule> matches = [];
        foreach (ParsedRule rule in _rules)
        {
            if (string.Equals(rule.AllowedHost, normalizedHost, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(rule);
            }
        }

        return matches;
    }

    private async Task<(Dictionary<string, string>? SwappedHeaders, List<string> Secrets)> ValidateAndResolveSecretsAsync(
        List<KeyValuePair<string, string>> requestHeaders,
        List<ParsedRule> hostRules,
        CancellationToken ct)
    {
        Dictionary<string, string> swapped = new(StringComparer.OrdinalIgnoreCase);
        List<string> secrets = [];

        foreach (ParsedRule rule in hostRules)
        {
            string? matchingHeaderValue = FindSingleHeaderValue(requestHeaders, rule.HeaderName);
            if (matchingHeaderValue is null)
            {
                return (null, []);
            }

            if (!FixedTimeEqualsUtf8(matchingHeaderValue, rule.ExpectedHeaderValueBytes))
            {
                return (null, []);
            }

            string? secret = await ResolveSecretAsync(rule.CredentialRef, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(secret) || HttpProxyPrimitives.HasCrlf(secret))
            {
                return (null, []);
            }

            secrets.Add(secret);
            swapped[rule.HeaderName] = rule.HeaderPrefix + secret;
        }

        return (swapped, secrets);
    }

    private static string? FindSingleHeaderValue(List<KeyValuePair<string, string>> headers, string headerName)
    {
        string? found = null;
        foreach (KeyValuePair<string, string> header in headers)
        {
            if (!string.Equals(header.Key, headerName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (found is not null)
            {
                return null;
            }

            found = header.Value;
        }

        return found;
    }

    private async ValueTask<string?> ResolveSecretAsync(string credentialRef, CancellationToken ct)
    {
        try
        {
            if (_credentialResolver is not null)
            {
                return await _credentialResolver.ResolveSecretAsync(credentialRef, ct).ConfigureAwait(false);
            }

            if (_secretLookup is not null)
            {
                return await _secretLookup(credentialRef, ct).ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task ForwardAndScrubAsync(
        NetworkStream clientStream,
        ParsedRequest request,
        Uri targetUri,
        string normalizedHost,
        IPAddress resolvedAddress,
        Dictionary<string, string> swappedHeaders,
        List<string> secrets,
        CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(s_ioTimeout);

        using Socket upstream = new(resolvedAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        Stream? upstreamStream = null;
        try
        {
            await upstream.ConnectAsync(new IPEndPoint(resolvedAddress, targetUri.Port), timeoutCts.Token).ConfigureAwait(false);
            upstreamStream = await OpenUpstreamStreamAsync(upstream, normalizedHost, timeoutCts.Token).ConfigureAwait(false);

            using PooledBufferWriter outboundBuffer = new(256);
            WriteOutboundRequest(outboundBuffer, request, targetUri, swappedHeaders);
            await upstreamStream.WriteAsync(outboundBuffer.WrittenMemory, timeoutCts.Token).ConfigureAwait(false);
            if (request.Body.Length > 0)
            {
                await upstreamStream.WriteAsync(request.Body, timeoutCts.Token).ConfigureAwait(false);
            }

            await upstreamStream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

            await EgressResponseSanitizer
                .ForwardSanitizedResponseAsync(upstreamStream, clientStream, MaxResponseBytes, secrets, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
        {
            await HttpProxyPrimitives.TrySendStaticAsync(clientStream, HttpProxyPrimitives.BadGatewayResponse, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            if (upstreamStream is not null)
            {
                await upstreamStream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<Stream> OpenUpstreamStreamAsync(Socket upstream, string targetHost, CancellationToken ct)
    {
        NetworkStream network = new(upstream, ownsSocket: false);
        if (!string.Equals(_allowedScheme, "https", StringComparison.Ordinal))
        {
            return network;
        }

        SslStream ssl = new(network, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = targetHost }, ct)
                .ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool FixedTimeEqualsUtf8(string actual, byte[] expected)
    {
        int maxBytes = Encoding.UTF8.GetMaxByteCount(actual.Length);
        byte[]? rented = maxBytes > StackallocSecretBytes ? ArrayPool<byte>.Shared.Rent(maxBytes) : null;
        try
        {
            Span<byte> actualBuf = rented is null ? stackalloc byte[StackallocSecretBytes] : rented;
            int written = Encoding.UTF8.GetBytes(actual.AsSpan(), actualBuf);
            return CryptographicOperations.FixedTimeEquals(actualBuf[..written], expected);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static void WriteOutboundRequest(
        PooledBufferWriter buffer,
        ParsedRequest request,
        Uri targetUri,
        Dictionary<string, string> swappedHeaders)
    {
        string pathAndQuery = string.IsNullOrEmpty(targetUri.PathAndQuery) ? "/" : targetUri.PathAndQuery;
        WriteAscii(buffer, request.Method);
        WriteAscii(buffer, " "u8);
        WriteAscii(buffer, pathAndQuery);
        WriteAscii(buffer, " HTTP/1.1\r\n"u8);

        foreach (KeyValuePair<string, string> header in request.Headers)
        {
            if (ShouldSkipOutboundHeader(header.Key) || swappedHeaders.ContainsKey(header.Key))
            {
                continue;
            }

            WriteAscii(buffer, header.Key);
            WriteAscii(buffer, ": "u8);
            WriteAscii(buffer, header.Value);
            WriteAscii(buffer, "\r\n"u8);
        }

        foreach (KeyValuePair<string, string> injected in swappedHeaders)
        {
            WriteAscii(buffer, injected.Key);
            WriteAscii(buffer, ": "u8);
            WriteAscii(buffer, injected.Value);
            WriteAscii(buffer, "\r\n"u8);
        }

        WriteAscii(buffer, "Connection: close\r\n\r\n"u8);
    }

    private static void WriteAscii(PooledBufferWriter buffer, ReadOnlySpan<byte> bytes) => buffer.Write(bytes);

    private static void WriteAscii(PooledBufferWriter buffer, string value)
    {
        if (value.Length == 0)
        {
            return;
        }

        Span<byte> dest = buffer.GetSpan(value.Length);
        int written = Encoding.ASCII.GetBytes(value.AsSpan(), dest);
        buffer.Advance(written);
    }

    private static bool ShouldSkipOutboundHeader(string name) =>
        string.Equals(name, "Proxy-Connection", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase);

    private static async Task<ParsedRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        HttpProxyPrimitives.PooledHeaderBlock? block = await HttpProxyPrimitives
            .ReadHeaderBlockPooledAsync(stream, s_ioTimeout, ct: ct)
            .ConfigureAwait(false);
        if (block is null)
        {
            return null;
        }

        using HttpProxyPrimitives.PooledHeaderBlock ownedBlock = block.Value;
        if (!TryParseRequestHead(ownedBlock.HeaderSpan, out string method, out string target, out List<KeyValuePair<string, string>> headers, out int contentLength))
        {
            return null;
        }

        ReadOnlyMemory<byte> trailingMemory = ownedBlock.TrailingMemory;
        byte[] body;
        if (contentLength > 0 && trailingMemory.Length < contentLength)
        {
            byte[] fullBody = new byte[contentLength];
            trailingMemory.Span.CopyTo(fullBody);
            int initialLength = trailingMemory.Length;

            using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(s_ioTimeout);
            body = await ReadRemainingBodyAsync(stream, fullBody, initialLength, contentLength, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        else
        {
            body = trailingMemory.IsEmpty ? [] : trailingMemory.ToArray();
        }

        return new ParsedRequest(method, target, headers, body);
    }

    private static bool TryParseRequestHead(
        ReadOnlySpan<byte> headerSpan,
        out string method,
        out string target,
        out List<KeyValuePair<string, string>> headers,
        out int contentLength)
    {
        method = string.Empty;
        target = string.Empty;
        headers = [];
        contentLength = 0;

        int firstLineEnd = HttpProxyPrimitives.FindCrlf(headerSpan);
        ReadOnlySpan<byte> firstLine = TrimAsciiSpaces(firstLineEnd >= 0 ? headerSpan[..firstLineEnd] : headerSpan);
        if (!TryParseRequestLine(firstLine, out method, out target))
        {
            return false;
        }

        ReadOnlySpan<byte> remaining = firstLineEnd >= 0 ? headerSpan[(firstLineEnd + 2)..] : ReadOnlySpan<byte>.Empty;
        while (!remaining.IsEmpty)
        {
            int lineEnd = HttpProxyPrimitives.FindCrlf(remaining);
            ReadOnlySpan<byte> line = lineEnd >= 0 ? remaining[..lineEnd] : remaining;
            remaining = lineEnd >= 0 ? remaining[(lineEnd + 2)..] : ReadOnlySpan<byte>.Empty;
            if (line.IsEmpty)
            {
                continue;
            }

            int colon = line.IndexOf((byte)':');
            if (colon <= 0)
            {
                return false;
            }

            ReadOnlySpan<byte> nameBytes = TrimAsciiSpaces(line[..colon]);
            ReadOnlySpan<byte> valueBytes = TrimAsciiSpaces(line[(colon + 1)..]);
            headers.Add(new KeyValuePair<string, string>(Encoding.ASCII.GetString(nameBytes), Encoding.ASCII.GetString(valueBytes)));
            if (Ascii.EqualsIgnoreCase(nameBytes, "Content-Length"u8)
                && int.TryParse(valueBytes, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedLength))
            {
                contentLength = parsedLength;
            }
        }

        return contentLength <= MaxResponseBytes;
    }

    private static bool TryParseRequestLine(ReadOnlySpan<byte> firstLine, out string method, out string target)
    {
        method = string.Empty;
        target = string.Empty;

        int sp1 = firstLine.IndexOf((byte)' ');
        if (sp1 <= 0)
        {
            return false;
        }

        ReadOnlySpan<byte> afterMethod = TrimAsciiSpacesStart(firstLine[(sp1 + 1)..]);
        int sp2 = afterMethod.IndexOf((byte)' ');
        if (sp2 <= 0 || TrimAsciiSpaces(afterMethod[(sp2 + 1)..]).IsEmpty)
        {
            return false;
        }

        method = Encoding.ASCII.GetString(firstLine[..sp1]);
        target = Encoding.ASCII.GetString(afterMethod[..sp2]);
        return true;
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

    private static async Task<byte[]> ReadRemainingBodyAsync(
        NetworkStream stream,
        byte[] body,
        int offset,
        int contentLength,
        CancellationToken ct)
    {
        while (offset < contentLength)
        {
            int read = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            offset += read;
        }

        return offset == contentLength ? body : body[..offset];
    }

    private sealed record ParsedRule(
        string AllowedHost,
        string HeaderName,
        byte[] ExpectedHeaderValueBytes,
        string CredentialRef,
        string HeaderPrefix);

    private sealed record ParsedRequest(
        string Method,
        string Target,
        List<KeyValuePair<string, string>> Headers,
        byte[] Body);
}
