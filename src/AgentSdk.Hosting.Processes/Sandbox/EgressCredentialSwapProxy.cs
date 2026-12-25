using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Security;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Harness-agnostic loopback HTTP credential-swap proxy that replaces opaque placeholder tokens
/// with host-held credentials strictly when an outbound request matches an allowlisted
/// <c>(host, port, scheme)</c> tuple and passes SSRF validation.
/// </summary>
public sealed class EgressCredentialSwapProxy : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const int IoTimeoutSeconds = 15;
    private const string RedactedPlaceholder = "[REDACTED]";

    private static readonly byte[] s_forbiddenResponse =
        Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");

    private static readonly byte[] s_badRequestResponse =
        Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");

    private static readonly byte[] s_badGatewayResponse =
        Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");

    private readonly Socket _listener;
    private readonly ParsedRule[] _rules;
    private readonly ICredentialResolver? _credentialResolver;
    private readonly Func<string, CancellationToken, ValueTask<string?>>? _secretLookup;
    private readonly string _allowedScheme;
    private readonly int _allowedPort;
    private readonly bool _allowLoopback;
    private readonly Func<string, CancellationToken, ValueTask<IPAddress[]>>? _dnsResolver;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _acceptLoopTask;
    private int _disposed;

    private EgressCredentialSwapProxy(
        Socket listener,
        Uri proxyUri,
        int port,
        ParsedRule[] rules,
        ICredentialResolver? credentialResolver,
        Func<string, CancellationToken, ValueTask<string?>>? secretLookup,
        string allowedScheme,
        int allowedPort,
        bool allowLoopback,
        Func<string, CancellationToken, ValueTask<IPAddress[]>>? dnsResolver)
    {
        _listener = listener;
        ProxyUri = proxyUri;
        Port = port;
        _rules = rules;
        _credentialResolver = credentialResolver;
        _secretLookup = secretLookup;
        _allowedScheme = allowedScheme;
        _allowedPort = allowedPort;
        _allowLoopback = allowLoopback;
        _dnsResolver = dnsResolver;
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_shutdownCts.Token));
    }

    /// <summary>Gets the loopback HTTP proxy URI clients connect to.</summary>
    public Uri ProxyUri { get; }

    /// <summary>Gets the bound TCP loopback port.</summary>
    public int Port { get; }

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
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _shutdownCts.CancelAsync().ConfigureAwait(false);
        _listener.Dispose();

        try
        {
#pragma warning disable VSTHRD003
            await _acceptLoopTask.ConfigureAwait(false);
#pragma warning restore VSTHRD003
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }

        _shutdownCts.Dispose();
    }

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
        Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(64);
            int port = ((IPEndPoint)listener.LocalEndPoint!).Port;
            Uri proxyUri = new($"http://{IPAddress.Loopback}:{port}/");
            return Task.FromResult(new EgressCredentialSwapProxy(
                listener,
                proxyUri,
                port,
                parsedRules,
                credentialResolver,
                secretLookup,
                normalizedScheme,
                effectivePort,
                allowLoopback,
                dnsResolver));
        }
        catch
        {
            listener.Dispose();
            throw;
        }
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

            string host = NormalizeHost(rule.AllowedHost);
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

    private static string? ValidateRule(EgressCredentialSwapRule rule)
    {
        if (rule is null)
        {
            return "Credential-swap rules must not contain null entries.";
        }

        if (string.IsNullOrWhiteSpace(rule.AllowedHost)
            || rule.AllowedHost.Contains('*', StringComparison.Ordinal)
            || HasForbiddenHostChars(rule.AllowedHost))
        {
            return $"Invalid exact AllowedHost '{rule.AllowedHost}'.";
        }

        if (string.IsNullOrWhiteSpace(rule.HeaderName) || HasForbiddenHeaderNameChars(rule.HeaderName))
        {
            return $"Invalid HeaderName '{rule.HeaderName}'.";
        }

        if (string.IsNullOrWhiteSpace(rule.PlaceholderToken) || HasCrlf(rule.PlaceholderToken))
        {
            return "PlaceholderToken must be non-empty and must not contain CR/LF.";
        }

        if (string.IsNullOrWhiteSpace(rule.CredentialRef))
        {
            return "CredentialRef must be non-empty.";
        }

        if (rule.HeaderPrefix is not null && HasCrlf(rule.HeaderPrefix))
        {
            return "HeaderPrefix must not contain CR/LF.";
        }

        return null;
    }

    private static string NormalizeHost(string host)
    {
        string trimmed = host.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']')
        {
            trimmed = trimmed[1..^1];
        }

        return trimmed.TrimEnd('.');
    }

    private static bool HasForbiddenHostChars(string value)
    {
        foreach (char c in value.Trim())
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '/' or '\\' or ':')
            {
                return true;
            }
        }

        return false;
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

    private static bool HasCrlf(string value) =>
        value.Contains('\r', StringComparison.Ordinal) || value.Contains('\n', StringComparison.Ordinal);

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using NetworkStream clientStream = new(client, ownsSocket: false);
                ParsedRequest? request = await ReadRequestAsync(clientStream, ct).ConfigureAwait(false);
                if (request is null)
                {
                    await SendStaticAsync(clientStream, s_badRequestResponse, ct).ConfigureAwait(false);
                    return;
                }

                await ProcessRequestAsync(clientStream, request, ct).ConfigureAwait(false);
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
            await SendStaticAsync(clientStream, s_forbiddenResponse, ct).ConfigureAwait(false);
            return;
        }

        if (!TryValidateTarget(request, out Uri? targetUri, out string normalizedHost))
        {
            await SendStaticAsync(clientStream, s_forbiddenResponse, ct).ConfigureAwait(false);
            return;
        }

        List<ParsedRule> hostRules = MatchExactRules(normalizedHost);
        if (hostRules.Count == 0)
        {
            await SendStaticAsync(clientStream, s_forbiddenResponse, ct).ConfigureAwait(false);
            return;
        }

        IPAddress? resolved = await ResolveAndCheckSsrfAsync(normalizedHost, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            await SendStaticAsync(clientStream, s_forbiddenResponse, ct).ConfigureAwait(false);
            return;
        }

        (Dictionary<string, string>? swappedHeaders, List<string> resolvedSecrets) =
            await ValidateAndResolveSecretsAsync(request.Headers, hostRules, ct).ConfigureAwait(false);
        if (swappedHeaders is null)
        {
            await SendStaticAsync(clientStream, s_forbiddenResponse, ct).ConfigureAwait(false);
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

        normalizedHost = NormalizeHost(parsed.Host);
        if (normalizedHost.Length == 0)
        {
            return false;
        }

        if (!ValidateHostHeader(request.Headers, normalizedHost, parsed.Port))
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
            if (!string.Equals(NormalizeHost(hostPart), targetHost, StringComparison.OrdinalIgnoreCase))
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

    private async Task<IPAddress?> ResolveAndCheckSsrfAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return IsBlocked(literal) ? null : literal;
        }

        IPAddress[] addresses;
        try
        {
            addresses = _dnsResolver is not null
                ? await _dnsResolver(host, ct).ConfigureAwait(false)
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

        foreach (IPAddress address in addresses)
        {
            if (IsBlocked(address))
            {
                return null;
            }
        }

        return addresses[0];
    }

    private bool IsBlocked(IPAddress address) =>
        SsrfAddressClassifier.IsBlockedAddress(
            address,
            allowLoopback: _allowLoopback,
            includeLocalInterfaces: !_allowLoopback);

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

            byte[] actualBytes = Encoding.UTF8.GetBytes(matchingHeaderValue);
            if (!CryptographicOperations.FixedTimeEquals(actualBytes, rule.ExpectedHeaderValueBytes))
            {
                return (null, []);
            }

            string? secret = await ResolveSecretAsync(rule.CredentialRef, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(secret) || HasCrlf(secret))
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
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(IoTimeoutSeconds));

        using Socket upstream = new(resolvedAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        Stream? upstreamStream = null;
        try
        {
            await upstream.ConnectAsync(new IPEndPoint(resolvedAddress, targetUri.Port), timeoutCts.Token).ConfigureAwait(false);
            upstreamStream = await OpenUpstreamStreamAsync(upstream, normalizedHost, timeoutCts.Token).ConfigureAwait(false);

            byte[] outboundBytes = BuildOutboundRequest(request, targetUri, swappedHeaders);
            await upstreamStream.WriteAsync(outboundBytes, timeoutCts.Token).ConfigureAwait(false);
            if (request.Body.Length > 0)
            {
                await upstreamStream.WriteAsync(request.Body, timeoutCts.Token).ConfigureAwait(false);
            }

            await upstreamStream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

            byte[] sanitizedResponse = await ReadAndSanitizeResponseAsync(upstreamStream, secrets, timeoutCts.Token).ConfigureAwait(false);
            await clientStream.WriteAsync(sanitizedResponse, timeoutCts.Token).ConfigureAwait(false);
            await clientStream.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
        {
            await TrySendStaticAsync(clientStream, s_badGatewayResponse, ct).ConfigureAwait(false);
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

    private static byte[] BuildOutboundRequest(
        ParsedRequest request,
        Uri targetUri,
        Dictionary<string, string> swappedHeaders)
    {
        StringBuilder sb = new(256);
        string pathAndQuery = string.IsNullOrEmpty(targetUri.PathAndQuery) ? "/" : targetUri.PathAndQuery;
        sb.Append(request.Method).Append(' ').Append(pathAndQuery).Append(" HTTP/1.1\r\n");

        foreach (KeyValuePair<string, string> header in request.Headers)
        {
            if (ShouldSkipOutboundHeader(header.Key) || swappedHeaders.ContainsKey(header.Key))
            {
                continue;
            }

            sb.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        }

        foreach (KeyValuePair<string, string> injected in swappedHeaders)
        {
            sb.Append(injected.Key).Append(": ").Append(injected.Value).Append("\r\n");
        }

        sb.Append("Connection: close\r\n\r\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static bool ShouldSkipOutboundHeader(string name) =>
        string.Equals(name, "Proxy-Connection", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase);

    private static async Task<byte[]> ReadAndSanitizeResponseAsync(
        Stream upstream,
        List<string> secrets,
        CancellationToken ct)
    {
        byte[] raw = await ReadBoundedStreamAsync(upstream, MaxResponseBytes, ct).ConfigureAwait(false);
        int headerEnd = FindHeaderTerminatorEnd(raw);
        if (headerEnd < 0)
        {
            return s_badGatewayResponse;
        }

        string headerText = Encoding.Latin1.GetString(raw.AsSpan(0, headerEnd));
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return s_badGatewayResponse;
        }

        byte[] body = raw[headerEnd..];
        string sanitizedHeaders = BuildSanitizedResponseHeaders(lines, secrets, out bool isChunked, out bool isTextBody);
        if (isChunked)
        {
            body = DecodeChunkedBody(body);
        }

        byte[] sanitizedBody = SanitizeBodyBytes(body, secrets, isTextBody);
        StringBuilder response = new(sanitizedHeaders.Length + 64);
        response.Append(sanitizedHeaders);
        response.Append("Content-Length: ").Append(sanitizedBody.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        response.Append("Connection: close\r\n\r\n");

        byte[] headBytes = Encoding.UTF8.GetBytes(response.ToString());
        byte[] result = new byte[headBytes.Length + sanitizedBody.Length];
        headBytes.CopyTo(result, 0);
        sanitizedBody.CopyTo(result, headBytes.Length);
        return result;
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
        string scrubbed = value;
        foreach (string secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret))
            {
                scrubbed = scrubbed.Replace(secret, RedactedPlaceholder, StringComparison.Ordinal);
            }
        }

        return IsSensitiveResponseHeader(name) ? RedactedPlaceholder : SecretRedactor.Redact(scrubbed);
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

    private static byte[] SanitizeBodyBytes(byte[] body, List<string> secrets, bool isTextBody)
    {
        if (body.Length == 0)
        {
            return body;
        }

        if (isTextBody)
        {
            string text = Encoding.UTF8.GetString(body);
            string scrubbed = ScrubSecrets(text, secrets);
            return Encoding.UTF8.GetBytes(scrubbed);
        }

        return ReplaceRawSecrets(body, secrets);
    }

    private static byte[] ReplaceRawSecrets(byte[] body, List<string> secrets)
    {
        byte[] current = body;
        byte[] replacement = Encoding.UTF8.GetBytes(RedactedPlaceholder);
        foreach (string secret in secrets)
        {
            if (string.IsNullOrEmpty(secret))
            {
                continue;
            }

            byte[] needle = Encoding.UTF8.GetBytes(secret);
            if (current.AsSpan().IndexOf(needle) >= 0)
            {
                current = ReplaceAllBytes(current, needle, replacement);
            }
        }

        return current;
    }

    private static byte[] ReplaceAllBytes(byte[] source, byte[] needle, byte[] replacement)
    {
        ArrayBufferWriter<byte> writer = new(source.Length);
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

    private static byte[] DecodeChunkedBody(byte[] chunked)
    {
        ArrayBufferWriter<byte> output = new(chunked.Length);
        int offset = 0;

        while (offset < chunked.Length)
        {
            int lineEnd = FindCrlf(chunked.AsSpan(offset));
            if (lineEnd < 0)
            {
                break;
            }

            string sizeText = Encoding.ASCII.GetString(chunked.AsSpan(offset, lineEnd));
            int semi = sizeText.IndexOf(';');
            if (semi >= 0)
            {
                sizeText = sizeText[..semi];
            }

            if (!int.TryParse(sizeText.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int chunkSize) || chunkSize < 0)
            {
                break;
            }

            offset += lineEnd + 2;
            if (chunkSize == 0 || offset + chunkSize > chunked.Length)
            {
                break;
            }

            output.Write(chunked.AsSpan(offset, chunkSize));
            offset += chunkSize + 2;
        }

        return output.WrittenMemory.ToArray();
    }

    private static int FindCrlf(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i <= data.Length - 2; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static async Task<ParsedRequest?> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(IoTimeoutSeconds));

        byte[] buffer = new byte[MaxHeaderBytes];
        int totalRead = 0;
        int headerEnd = -1;

        while (totalRead < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead), timeoutCts.Token).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            totalRead += read;
            headerEnd = FindHeaderTerminatorEnd(buffer.AsSpan(0, totalRead));
            if (headerEnd >= 0)
            {
                break;
            }
        }

        if (headerEnd < 0)
        {
            return null;
        }

        return await ParseRequestHeadersAndBodyAsync(buffer, totalRead, headerEnd, stream, timeoutCts.Token)
            .ConfigureAwait(false);
    }

    private static async Task<ParsedRequest?> ParseRequestHeadersAndBodyAsync(
        byte[] buffer,
        int totalRead,
        int headerEnd,
        NetworkStream stream,
        CancellationToken ct)
    {
        string headerText = Encoding.ASCII.GetString(buffer.AsSpan(0, headerEnd));
        string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return null;
        }

        string[] requestLineParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLineParts.Length < 3)
        {
            return null;
        }

        List<KeyValuePair<string, string>> headers = [];
        int contentLength = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                return null;
            }

            string name = lines[i][..colon].Trim();
            string value = lines[i][(colon + 1)..].Trim();
            headers.Add(new KeyValuePair<string, string>(name, value));
            if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedLength))
            {
                contentLength = parsedLength;
            }
        }

        byte[] trailing = totalRead > headerEnd ? buffer[headerEnd..totalRead] : [];
        if (contentLength > MaxResponseBytes)
        {
            return null;
        }

        byte[] body = contentLength > 0 && trailing.Length < contentLength
            ? await ReadRemainingBodyAsync(stream, trailing, contentLength, ct).ConfigureAwait(false)
            : trailing;

        return new ParsedRequest(requestLineParts[0], requestLineParts[1], headers, body);
    }

    private static async Task<byte[]> ReadRemainingBodyAsync(NetworkStream stream, byte[] trailing, int contentLength, CancellationToken ct)
    {
        byte[] body = new byte[contentLength];
        trailing.CopyTo(body, 0);
        int offset = trailing.Length;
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

    private static async Task<byte[]> ReadBoundedStreamAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        ArrayBufferWriter<byte> output = new(4096);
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

            return output.WrittenMemory.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int FindHeaderTerminatorEnd(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i + 4;
            }
        }

        return -1;
    }

    private static Task SendStaticAsync(NetworkStream stream, byte[] response, CancellationToken ct) =>
        stream.WriteAsync(response, ct).AsTask();

    private static async Task TrySendStaticAsync(NetworkStream stream, byte[] response, CancellationToken ct)
    {
        try
        {
            await stream.WriteAsync(response, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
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
