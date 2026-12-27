using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using NATS.Client.Core;
using NATS.NKeys;

namespace AgentSdk.Nats.Security;

/// <summary>
/// NATS Auth Callout responder listening on <c>$SYS.REQ.USER.AUTH</c>.
/// Supports Curve/XKey encryption when <c>Nats-Server-Xkey</c> is present, issues short-lived
/// scoped user JWTs via <see cref="NatsScopedUserIssuer"/>, and silently drops unauthorized or
/// malformed requests without replying or leaking failure reasons.
/// </summary>
public sealed class NatsAuthCalloutService : IAsyncDisposable
{
    /// <summary>The system subject on which NATS servers dispatch Auth Callout requests.</summary>
    public const string AuthRequestSubject = "$SYS.REQ.USER.AUTH";

    /// <summary>The NATS header carrying the server public Curve XKey for sealed exchanges.</summary>
    public const string ServerXKeyHeader = "Nats-Server-Xkey";

    private readonly INatsConnection _connection;
    private readonly NatsScopedUserIssuer _issuer;
    private readonly Func<AuthCalloutRequestClaims, CancellationToken, ValueTask<NatsScopedUserIssuer.ScopedUserRequest?>> _authenticator;
    private readonly KeyPair? _encryptionKeyPair;
    private readonly Action<string>? _onSilentlyDropped;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private INatsSub<byte[]>? _subscription;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsAuthCalloutService"/>.
    /// </summary>
    /// <param name="connection">NATS connection subscribed to <see cref="AuthRequestSubject"/>.</param>
    /// <param name="issuer">Scoped JWT issuer signing user and authorization response JWTs.</param>
    /// <param name="authenticator">
    /// Callback authenticating a verified callout request. Returning <see langword="null"/> silently
    /// drops the request without replying on the wire.
    /// </param>
    /// <param name="encryptionKeyPair">
    /// Optional Curve (<see cref="PrefixByte.Curve"/>) key pair used to open and seal payloads when
    /// the <see cref="ServerXKeyHeader"/> header is present.
    /// </param>
    /// <param name="onSilentlyDropped">
    /// Optional local diagnostic callback receiving an internal reason code (never transmitted over NATS).
    /// </param>
    public NatsAuthCalloutService(
        INatsConnection connection,
        NatsScopedUserIssuer issuer,
        Func<AuthCalloutRequestClaims, CancellationToken, ValueTask<NatsScopedUserIssuer.ScopedUserRequest?>> authenticator,
        KeyPair? encryptionKeyPair = null,
        Action<string>? onSilentlyDropped = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(authenticator);

        if (encryptionKeyPair is not null && encryptionKeyPair.Prefix != PrefixByte.Curve)
        {
            throw new ArgumentException("Encryption key pair must have PrefixByte.Curve.", nameof(encryptionKeyPair));
        }

        _connection = connection;
        _issuer = issuer;
        _authenticator = authenticator;
        _encryptionKeyPair = encryptionKeyPair;
        _onSilentlyDropped = onSilentlyDropped;
    }

    /// <summary>Starts listening for Auth Callout requests on <see cref="AuthRequestSubject"/>.</summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task StartAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_loopTask is not null)
        {
            return;
        }

        INatsSub<byte[]> sub = await _connection
            .SubscribeCoreAsync(
                AuthRequestSubject,
                serializer: NatsRawSerializer<byte[]>.Default,
                cancellationToken: ct)
            .ConfigureAwait(false);

        CancellationTokenSource cts = new();
        _subscription = sub;
        _cts = cts;
        _loopTask = RunLoopAsync(sub, cts.Token);
    }

    /// <summary>Stops listening for Auth Callout requests and drains the background loop.</summary>
    /// <param name="ct">Cancellation token.</param>
    public async ValueTask StopAsync(CancellationToken ct = default)
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _cts, null);
        Task? loopTask = Interlocked.Exchange(ref _loopTask, null);
        INatsSub<byte[]>? sub = Interlocked.Exchange(ref _subscription, null);

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (sub is not null)
        {
            await sub.DisposeAsync().ConfigureAwait(false);
        }

        if (loopTask is not null)
        {
            try
            {
                await loopTask.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
        }

        cts?.Dispose();
    }

    /// <summary>
    /// Processes a single raw Auth Callout request payload (sealed or unsealed) and returns the
    /// response bytes (sealed if <paramref name="serverXKey"/> was supplied), or <see langword="null"/>
    /// when the request must be silently dropped.
    /// </summary>
    /// <param name="payload">Raw message bytes received on <see cref="AuthRequestSubject"/>.</param>
    /// <param name="serverXKey">Value of the <see cref="ServerXKeyHeader"/> header, if present.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Encoded response JWT bytes, or <see langword="null"/> to silently drop.</returns>
    public async ValueTask<byte[]?> ProcessRequestAsync(
        ReadOnlyMemory<byte> payload,
        string? serverXKey,
        CancellationToken ct = default)
    {
        if (payload.IsEmpty)
        {
            RecordDrop("empty_payload");
            return null;
        }

        ReadOnlyMemory<byte> jwtBytes;
        if (string.IsNullOrWhiteSpace(serverXKey))
        {
            jwtBytes = payload;
        }
        else
        {
            byte[]? opened = TryOpenSealedPayload(payload, serverXKey);
            if (opened is null)
            {
                RecordDrop("xkey_open_failed");
                return null;
            }

            jwtBytes = opened;
        }

        AuthCalloutRequestClaims? claims = DecodeVerifiedRequest(jwtBytes.Span, serverXKey);
        if (claims is null)
        {
            return null;
        }

        NatsScopedUserIssuer.ScopedUserRequest? userRequest = await TryAuthenticateAsync(claims, ct).ConfigureAwait(false);
        if (userRequest is null)
        {
            RecordDrop("unauthorized");
            return null;
        }

        string serverId = claims.AuthorizationRequest!.NatsServer!.Id!;
        string userNKey = claims.AuthorizationRequest.UserNKey!;
        if (!string.Equals(userRequest.UserPublicKey, userNKey, StringComparison.Ordinal))
        {
            RecordDrop("user_nkey_mismatch");
            return null;
        }

        NatsScopedUserIssuer.IssuedUserJwt issued = _issuer.IssueUserJwt(
            userRequest with { Audience = userRequest.Audience ?? serverId });
        string responseJwt = _issuer.EncodeAuthorizationResponse(serverId, userNKey, issued.Jwt);
        byte[] responseBytes = Encoding.UTF8.GetBytes(responseJwt);

        return string.IsNullOrWhiteSpace(serverXKey)
            ? responseBytes
            : _encryptionKeyPair!.Seal(responseBytes, serverXKey);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
    }

    private async Task RunLoopAsync(INatsSub<byte[]> sub, CancellationToken ct)
    {
        try
        {
            await foreach (NatsMsg<byte[]> msg in sub.Msgs.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (msg.Data is null || string.IsNullOrWhiteSpace(msg.ReplyTo))
                {
                    RecordDrop("missing_data_or_reply");
                    continue;
                }

                string? serverXKey = null;
                if (msg.Headers is not null && msg.Headers.TryGetValue(ServerXKeyHeader, out var headerVal))
                {
                    serverXKey = headerVal.ToString();
                }

                byte[]? response = await ProcessRequestAsync(msg.Data, serverXKey, ct).ConfigureAwait(false);
                if (response is null)
                {
                    continue;
                }

                await msg.ReplyAsync(
                    response,
                    headers: null,
                    replyTo: null,
                    serializer: NatsRawSerializer<byte[]>.Default,
                    cancellationToken: ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Graceful stop.
        }
    }

    private byte[]? TryOpenSealedPayload(ReadOnlyMemory<byte> payload, string serverXKey)
    {
        if (_encryptionKeyPair is null || !KeyPair.IsValidPublicKey(PrefixByte.Curve, serverXKey))
        {
            return null;
        }

        byte[] sealedBytes = MemoryMarshal.TryGetArray(payload, out ArraySegment<byte> segment)
            && segment.Array is not null
            && segment.Offset == 0
            && segment.Count == segment.Array.Length
            ? segment.Array
            : payload.ToArray();

        try
        {
            return _encryptionKeyPair.Open(sealedBytes, serverXKey);
        }
        catch (NKeysException)
        {
            return null;
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private AuthCalloutRequestClaims? DecodeVerifiedRequest(ReadOnlySpan<byte> jwtBytes, string? serverXKey)
    {
        AuthCalloutRequestClaims? claims = NatsScopedUserIssuer.DecodeAndVerifyRequestClaims(jwtBytes);
        if (claims is null)
        {
            RecordDrop("invalid_request_jwt");
            return null;
        }

        AuthCalloutRequestClaims.AuthCalloutRequestBody? body = claims.AuthorizationRequest;
        if (body?.NatsServer is null
            || string.IsNullOrWhiteSpace(body.NatsServer.Id)
            || !KeyPair.IsValidPublicKey(PrefixByte.User, body.UserNKey))
        {
            RecordDrop("incomplete_request_claims");
            return null;
        }

        if (!string.IsNullOrWhiteSpace(serverXKey)
            && !string.IsNullOrWhiteSpace(body.NatsServer.XKey)
            && !string.Equals(serverXKey, body.NatsServer.XKey, StringComparison.Ordinal))
        {
            RecordDrop("xkey_header_mismatch");
            return null;
        }

        return claims;
    }

    private async ValueTask<NatsScopedUserIssuer.ScopedUserRequest?> TryAuthenticateAsync(
        AuthCalloutRequestClaims claims,
        CancellationToken ct)
    {
        try
        {
            return await _authenticator(claims, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void RecordDrop(string reason) => _onSilentlyDropped?.Invoke(reason);
}
