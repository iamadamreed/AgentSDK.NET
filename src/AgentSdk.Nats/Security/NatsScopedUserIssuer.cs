using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using NATS.Jwt;
using NATS.Jwt.Models;
using NATS.NKeys;

namespace AgentSdk.Nats.Security;

/// <summary>
/// Issues short-lived (5–15 minute) least-privilege NATS User JWTs and Auth Callout response JWTs
/// signed with an account or scoped signing-key <see cref="KeyPair"/>, while providing AOT-safe
/// base64url JWT decoding that never invokes reflection-based <c>NatsJwt.DecodeClaims&lt;T&gt;</c>.
/// </summary>
public sealed class NatsScopedUserIssuer
{
    /// <summary>Minimum permitted user JWT lifetime (5 minutes).</summary>
    public static readonly TimeSpan MinLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Default user JWT lifetime (10 minutes).</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(10);

    /// <summary>Maximum permitted user JWT lifetime (15 minutes).</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(15);

    private const int Ed25519SignatureLength = 64;

    private readonly KeyPair _signingKeyPair;
    private readonly SubjectRegistry _subjects;
    private readonly TimeProvider _timeProvider;
    private readonly string? _issuerAccountPublicKey;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsScopedUserIssuer"/>.
    /// </summary>
    /// <param name="signingKeyPair">Account key pair used to sign issued user and callout response JWTs.</param>
    /// <param name="subjects">Subject and bucket naming registry defining scoped permissions.</param>
    /// <param name="issuerAccountPublicKey">
    /// Optional owning account public key when <paramref name="signingKeyPair"/> is a scoped signing key.
    /// Defaults to <paramref name="signingKeyPair"/>'s public key.
    /// </param>
    /// <param name="timeProvider">Optional clock abstraction for deterministic issuance timestamps.</param>
    public NatsScopedUserIssuer(
        KeyPair signingKeyPair,
        SubjectRegistry subjects,
        string? issuerAccountPublicKey = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(signingKeyPair);
        ArgumentNullException.ThrowIfNull(subjects);

        if (signingKeyPair.Prefix != PrefixByte.Account)
        {
            throw new ArgumentException("Signing key pair must have PrefixByte.Account.", nameof(signingKeyPair));
        }

        string signingPublicKey = signingKeyPair.GetPublicKey();
        if (!string.IsNullOrWhiteSpace(issuerAccountPublicKey)
            && !KeyPair.IsValidPublicKey(PrefixByte.Account, issuerAccountPublicKey))
        {
            throw new ArgumentException("Issuer account public key is not a valid account NKey.", nameof(issuerAccountPublicKey));
        }

        _signingKeyPair = signingKeyPair;
        _subjects = subjects;
        _issuerAccountPublicKey = string.IsNullOrWhiteSpace(issuerAccountPublicKey)
            ? signingPublicKey
            : issuerAccountPublicKey;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Gets the public NKey of the signing key pair.</summary>
    public string SigningPublicKey => _signingKeyPair.GetPublicKey();

    /// <summary>Gets the owning account public NKey written to <c>issuer_account</c>.</summary>
    public string IssuerAccountPublicKey => _issuerAccountPublicKey ?? SigningPublicKey;

    /// <summary>
    /// Issues a short-lived least-privilege NATS User JWT for <paramref name="request"/>.
    /// </summary>
    /// <param name="request">Role, target identity, user NKey, and optional lifetime constraints.</param>
    /// <returns>The encoded JWT and summary of granted and denied subjects.</returns>
    public IssuedUserJwt IssueUserJwt(ScopedUserRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateUserRequest(request, out TimeSpan lifetime);

        (List<string> pubAllow, List<string> pubDeny, List<string> subAllow, List<string> subDeny) =
            BuildPermissions(request);

        DateTimeOffset issuedAt = _timeProvider.GetUtcNow();
        DateTimeOffset expiresAt = issuedAt.Add(lifetime);

        NatsUserClaims claims = NatsJwt.NewUserClaims(request.UserPublicKey);
        claims.Name = request.Name;
        claims.Audience = request.Audience ?? string.Empty;
        claims.Expires = expiresAt;
        claims.NotBefore = issuedAt;
        claims.User.Pub = new NatsPermission { Allow = pubAllow, Deny = pubDeny };
        claims.User.Sub = new NatsPermission { Allow = subAllow, Deny = subDeny };
        claims.User.Resp = new NatsResponsePermission
        {
            MaxMsgs = 1,
            Expires = TimeSpan.FromSeconds(30),
        };
        if (!string.Equals(IssuerAccountPublicKey, SigningPublicKey, StringComparison.Ordinal))
        {
            claims.User.IssuerAccount = IssuerAccountPublicKey;
        }

        string jwt = NatsJwt.EncodeUserClaims(claims, _signingKeyPair, issuedAt);
        return new IssuedUserJwt(
            Jwt: jwt,
            UserPublicKey: request.UserPublicKey,
            IssuerPublicKey: SigningPublicKey,
            Name: request.Name,
            IssuedAt: issuedAt,
            ExpiresAt: expiresAt,
            PublishAllow: pubAllow,
            SubscribeAllow: subAllow,
            PublishDeny: pubDeny,
            SubscribeDeny: subDeny);
    }

    /// <summary>
    /// Encodes a signed NATS Auth Callout authorization response JWT wrapping <paramref name="userJwt"/>.
    /// </summary>
    /// <param name="serverPublicKey">The requesting NATS server public key (<c>aud</c>).</param>
    /// <param name="userPublicKey">The authenticated user public key (<c>sub</c>).</param>
    /// <param name="userJwt">The issued user JWT to return to the server.</param>
    /// <param name="issuedAt">Optional issuance timestamp override.</param>
    /// <returns>The encoded authorization response JWT string.</returns>
    public string EncodeAuthorizationResponse(
        string serverPublicKey,
        string userPublicKey,
        string userJwt,
        DateTimeOffset? issuedAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverPublicKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(userPublicKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(userJwt);

        DateTimeOffset timestamp = issuedAt ?? _timeProvider.GetUtcNow();
        NatsAuthorizationResponseClaims responseClaims = NatsJwt.NewAuthorizationResponseClaims(userPublicKey);
        responseClaims.Audience = serverPublicKey;
        responseClaims.AuthorizationResponse.Jwt = userJwt;
        responseClaims.AuthorizationResponse.IssuerAccount = IssuerAccountPublicKey;

        return NatsJwt.EncodeAuthorizationResponseClaims(responseClaims, _signingKeyPair, timestamp);
    }

    /// <summary>
    /// Decodes an Auth Callout request JWT using AOT-safe source-generated JSON and verifies its
    /// Ed25519 signature against the server public NKey declared in <c>iss</c>.
    /// </summary>
    /// <param name="jwt">Raw three-segment JWT string.</param>
    /// <returns>The verified claims payload, or <see langword="null"/> if malformed or invalid.</returns>
    public static AuthCalloutRequestClaims? DecodeAndVerifyRequestClaims(string jwt) =>
        DecodeAndVerifyRequestClaims(jwt.AsSpan());

    internal static AuthCalloutRequestClaims? DecodeAndVerifyRequestClaims(ReadOnlySpan<char> jwt)
    {
        if (!TrySplitJwt(jwt, out ReadOnlySpan<char> header, out ReadOnlySpan<char> payload, out ReadOnlySpan<char> signature, out int lastDot))
        {
            return null;
        }

        int maxPayloadBytes = Base64Url.GetMaxDecodedLength(payload.Length);
        byte[] rentedPayload = ArrayPool<byte>.Shared.Rent(maxPayloadBytes);
        try
        {
            if (Base64Url.DecodeFromChars(payload, rentedPayload, out _, out int payloadLength) != OperationStatus.Done
                || payloadLength == 0)
            {
                return null;
            }

            AuthCalloutRequestClaims? claims = JsonSerializer.Deserialize(
                rentedPayload.AsSpan(0, payloadLength),
                NatsJsonContext.Default.AuthCalloutRequestClaims);
            if (claims is null || string.IsNullOrWhiteSpace(claims.Issuer))
            {
                return null;
            }

            _ = header;
            return VerifySegmentSignature(jwt[..lastDot], signature, claims.Issuer, PrefixByte.Server) ? claims : null;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedPayload);
        }
    }

    /// <summary>
    /// Decodes a NATS User JWT using AOT-safe source-generated JSON and verifies its Ed25519
    /// signature against <paramref name="expectedIssuerPublicKey"/> (or its <c>iss</c> claim when null).
    /// </summary>
    /// <param name="jwt">Raw three-segment JWT string.</param>
    /// <param name="expectedIssuerPublicKey">Optional expected account signing public key.</param>
    /// <returns>The verified user claims, or <see langword="null"/> if malformed or invalid.</returns>
    public static AuthCalloutUserClaims? DecodeAndVerifyUserClaims(
        string jwt,
        string? expectedIssuerPublicKey = null) =>
        DecodeAndVerifyUserClaims(jwt.AsSpan(), expectedIssuerPublicKey);

    internal static AuthCalloutUserClaims? DecodeAndVerifyUserClaims(
        ReadOnlySpan<char> jwt,
        string? expectedIssuerPublicKey = null)
    {
        if (!TrySplitJwt(jwt, out _, out ReadOnlySpan<char> payload, out ReadOnlySpan<char> signature, out int lastDot))
        {
            return null;
        }

        int maxPayloadBytes = Base64Url.GetMaxDecodedLength(payload.Length);
        byte[] rentedPayload = ArrayPool<byte>.Shared.Rent(maxPayloadBytes);
        try
        {
            if (Base64Url.DecodeFromChars(payload, rentedPayload, out _, out int payloadLength) != OperationStatus.Done
                || payloadLength == 0)
            {
                return null;
            }

            AuthCalloutUserClaims? claims = JsonSerializer.Deserialize(
                rentedPayload.AsSpan(0, payloadLength),
                NatsJsonContext.Default.AuthCalloutUserClaims);
            if (claims is null || string.IsNullOrWhiteSpace(claims.Issuer))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(expectedIssuerPublicKey)
                && !string.Equals(claims.Issuer, expectedIssuerPublicKey, StringComparison.Ordinal))
            {
                return null;
            }

            return VerifySegmentSignature(jwt[..lastDot], signature, claims.Issuer, PrefixByte.Account) ? claims : null;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedPayload);
        }
    }

    internal static AuthCalloutRequestClaims? DecodeAndVerifyRequestClaims(ReadOnlySpan<byte> utf8Jwt)
    {
        if (!TrySplitJwtUtf8(utf8Jwt, out ReadOnlySpan<byte> payload, out ReadOnlySpan<byte> signature, out int lastDot))
        {
            return null;
        }

        int maxPayloadBytes = Base64Url.GetMaxDecodedLength(payload.Length);
        byte[] rentedPayload = ArrayPool<byte>.Shared.Rent(maxPayloadBytes);
        try
        {
            if (Base64Url.DecodeFromUtf8(payload, rentedPayload, out _, out int payloadLength) != OperationStatus.Done
                || payloadLength == 0)
            {
                return null;
            }

            AuthCalloutRequestClaims? claims = JsonSerializer.Deserialize(
                rentedPayload.AsSpan(0, payloadLength),
                NatsJsonContext.Default.AuthCalloutRequestClaims);
            if (claims is null || string.IsNullOrWhiteSpace(claims.Issuer))
            {
                return null;
            }

            return VerifySegmentSignatureUtf8(utf8Jwt[..lastDot], signature, claims.Issuer, PrefixByte.Server)
                ? claims
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedPayload);
        }
    }

    private static void ValidateUserRequest(ScopedUserRequest request, out TimeSpan lifetime)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Name, nameof(request));
        if (!KeyPair.IsValidPublicKey(PrefixByte.User, request.UserPublicKey))
        {
            throw new ArgumentException("UserPublicKey must be a valid NKey user public key.", nameof(request));
        }

        lifetime = request.Lifetime ?? DefaultLifetime;
        if (lifetime < MinLifetime || lifetime > MaxLifetime)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                lifetime,
                $"Scoped user JWT lifetime must be between {MinLifetime.TotalMinutes} and {MaxLifetime.TotalMinutes} minutes.");
        }

        if (request.Role == ScopedRole.Worker && request.WorkerId is null)
        {
            throw new ArgumentException("WorkerId is required when issuing a worker-scoped JWT.", nameof(request));
        }

        if (request.Role == ScopedRole.Client && string.IsNullOrWhiteSpace(request.ClientId))
        {
            throw new ArgumentException("ClientId is required when issuing a client-scoped JWT.", nameof(request));
        }
    }

    private (List<string> PubAllow, List<string> PubDeny, List<string> SubAllow, List<string> SubDeny) BuildPermissions(
        ScopedUserRequest request) => request.Role switch
        {
            ScopedRole.Worker => BuildWorkerPermissions(request),
            ScopedRole.Client => BuildClientPermissions(request.ClientId!),
            ScopedRole.Governor => BuildGovernorPermissions(),
            ScopedRole.Gateway => BuildGatewayPermissions(),
            _ => throw new ArgumentOutOfRangeException(nameof(request), request.Role, "Unsupported scoped role."),
        };

    private (List<string>, List<string>, List<string>, List<string>) BuildWorkerPermissions(ScopedUserRequest request)
    {
        WorkerId workerId = request.WorkerId!.Value;
        string p = _subjects.SubjectPrefix;
        string wid = SubjectRegistry.SanitizeToken(workerId.Value);
        string poolSub = !string.IsNullOrWhiteSpace(request.PoolProfile)
            && !string.IsNullOrWhiteSpace(request.PoolOs)
            && !string.IsNullOrWhiteSpace(request.PoolHarness)
            ? _subjects.WorkQueuePoolWildcard(request.PoolProfile, request.PoolOs, request.PoolHarness)
            : $"{p}.fx.pool.*.*.*.*";

        List<string> pubAllow =
        [
            $"{p}.ev.*",
            $"{p}.worker.{wid}.>",
            $"$JS.ACK.{_subjects.WorkQueueStream}.>",
            $"$JS.API.STREAM.INFO.{_subjects.WorkQueueStream}",
            $"$JS.API.CONSUMER.MSG.NEXT.{_subjects.WorkQueueStream}.>",
            $"$JS.API.DIRECT.GET.{_subjects.CapabilitiesBucket}",
            $"$JS.API.DIRECT.GET.{_subjects.CapabilitiesBucket}.>",
            $"$KV.{_subjects.WorkersBucket}.{wid}",
            "_INBOX.>",
        ];
        List<string> pubDeny =
        [
            $"$KV.{_subjects.CapabilitiesBucket}.>",
            $"{p}.inbox.>",
            "$JS.API.STREAM.CREATE.>",
            "$JS.API.STREAM.DELETE.>",
            "$JS.API.STREAM.PURGE.>",
            "$SYS.>",
        ];
        List<string> subAllow =
        [
            $"{p}.worker.{wid}.>",
            _subjects.WorkQueueHostWildcard(workerId),
            poolSub,
            $"$KV.{_subjects.CapabilitiesBucket}.>",
            "_INBOX.>",
        ];
        List<string> subDeny =
        [
            "$SYS.>",
        ];
        return (pubAllow, pubDeny, subAllow, subDeny);
    }

    private (List<string>, List<string>, List<string>, List<string>) BuildClientPermissions(string clientId)
    {
        string p = _subjects.SubjectPrefix;
        string cid = SubjectRegistry.SanitizeToken(clientId);

        List<string> pubAllow =
        [
            _subjects.SessionCreateSubject(),
            _subjects.SessionListSubject(),
            $"{p}.session.*.send",
            $"{p}.session.*.snapshot",
            $"{p}.session.*.control",
            $"{p}.dev.{cid}.>",
            "_INBOX.>",
        ];
        List<string> pubDeny =
        [
            $"{p}.inbox.>",
            $"{p}.worker.>",
            $"{p}.fx.>",
            $"$KV.{_subjects.CapabilitiesBucket}.>",
            "$SYS.>",
        ];
        List<string> subAllow =
        [
            _subjects.ClientLiveSubject(clientId),
            "_INBOX.>",
        ];
        List<string> subDeny =
        [
            $"{p}.worker.>",
            $"{p}.fx.>",
            "$SYS.>",
        ];
        return (pubAllow, pubDeny, subAllow, subDeny);
    }

    private (List<string>, List<string>, List<string>, List<string>) BuildGovernorPermissions()
    {
        string p = _subjects.SubjectPrefix;
        return (
            [$"{p}.inbox.>", $"{p}.gate.>", $"{p}.run.cancel.>", $"{p}.status.>", $"{p}.ev.>", "_INBOX.>"],
            ["$SYS.>"],
            [$"{p}.>", "$JS.EVENT.ADVISORY.>", "_INBOX.>"],
            ["$SYS.>"]);
    }

    private (List<string>, List<string>, List<string>, List<string>) BuildGatewayPermissions()
    {
        string p = _subjects.SubjectPrefix;
        return (
            [$"{p}.session.>", $"{p}.run.in.>", $"{p}.mcp.>", $"{p}.fx.>", "_INBOX.>"],
            [$"{p}.inbox.>", "$SYS.>"],
            [$"{p}.dev.>", $"{p}.status.>", $"{p}.gate.>", $"{p}.mcp.>", "_INBOX.>"],
            ["$SYS.>"]);
    }

    private static bool TrySplitJwt(
        ReadOnlySpan<char> jwt,
        out ReadOnlySpan<char> header,
        out ReadOnlySpan<char> payload,
        out ReadOnlySpan<char> signature,
        out int lastDot)
    {
        header = default;
        payload = default;
        signature = default;
        lastDot = -1;

        if (jwt.IsWhiteSpace())
        {
            return false;
        }

        int firstDot = jwt.IndexOf('.');
        if (firstDot <= 0)
        {
            return false;
        }

        int relativeSecondDot = jwt[(firstDot + 1)..].IndexOf('.');
        if (relativeSecondDot <= 0)
        {
            return false;
        }

        int secondDot = firstDot + 1 + relativeSecondDot;
        if (secondDot >= jwt.Length - 1)
        {
            return false;
        }

        if (jwt[(secondDot + 1)..].IndexOf('.') >= 0)
        {
            return false;
        }

        header = jwt[..firstDot];
        payload = jwt[(firstDot + 1)..secondDot];
        signature = jwt[(secondDot + 1)..];
        lastDot = secondDot;

        return !header.IsWhiteSpace() && !payload.IsWhiteSpace() && !signature.IsWhiteSpace();
    }

    private static bool TrySplitJwtUtf8(
        ReadOnlySpan<byte> utf8Jwt,
        out ReadOnlySpan<byte> payload,
        out ReadOnlySpan<byte> signature,
        out int lastDot)
    {
        payload = default;
        signature = default;
        lastDot = -1;

        int firstDot = utf8Jwt.IndexOf((byte)'.');
        if (firstDot <= 0)
        {
            return false;
        }

        int relativeSecondDot = utf8Jwt[(firstDot + 1)..].IndexOf((byte)'.');
        if (relativeSecondDot <= 0)
        {
            return false;
        }

        int secondDot = firstDot + 1 + relativeSecondDot;
        if (secondDot >= utf8Jwt.Length - 1 || utf8Jwt[(secondDot + 1)..].IndexOf((byte)'.') >= 0)
        {
            return false;
        }

        ReadOnlySpan<byte> header = utf8Jwt[..firstDot];
        payload = utf8Jwt[(firstDot + 1)..secondDot];
        signature = utf8Jwt[(secondDot + 1)..];
        lastDot = secondDot;

        return !header.IsEmpty && !payload.IsEmpty && !signature.IsEmpty;
    }

    private static bool VerifySegmentSignature(
        ReadOnlySpan<char> signingInputChars,
        ReadOnlySpan<char> signatureBase64Url,
        string issuerPublicKey,
        PrefixByte expectedPrefix)
    {
        if (!KeyPair.IsValidPublicKey(expectedPrefix, issuerPublicKey))
        {
            return false;
        }

        byte[] signatureBytes = ArrayPool<byte>.Shared.Rent(Ed25519SignatureLength);
        byte[] signingInputBytes = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(signingInputChars.Length));
        try
        {
            if (Base64Url.DecodeFromChars(signatureBase64Url, signatureBytes.AsSpan(0, Ed25519SignatureLength), out _, out int sigLen) != OperationStatus.Done
                || sigLen != Ed25519SignatureLength)
            {
                return false;
            }

            int inputLen = Encoding.UTF8.GetBytes(signingInputChars, signingInputBytes);
            using KeyPair publicKey = KeyPair.FromPublicKey(issuerPublicKey);
            return publicKey.Verify(signingInputBytes.AsMemory(0, inputLen), signatureBytes.AsMemory(0, Ed25519SignatureLength));
        }
        catch (ArgumentException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(signatureBytes);
            ArrayPool<byte>.Shared.Return(signingInputBytes);
        }
    }

    private static bool VerifySegmentSignatureUtf8(
        ReadOnlySpan<byte> signingInputUtf8,
        ReadOnlySpan<byte> signatureBase64Url,
        string issuerPublicKey,
        PrefixByte expectedPrefix)
    {
        if (!KeyPair.IsValidPublicKey(expectedPrefix, issuerPublicKey))
        {
            return false;
        }

        byte[] signatureBytes = ArrayPool<byte>.Shared.Rent(Ed25519SignatureLength);
        byte[] signingInputBytes = ArrayPool<byte>.Shared.Rent(signingInputUtf8.Length);
        try
        {
            if (Base64Url.DecodeFromUtf8(signatureBase64Url, signatureBytes.AsSpan(0, Ed25519SignatureLength), out _, out int sigLen) != OperationStatus.Done
                || sigLen != Ed25519SignatureLength)
            {
                return false;
            }

            signingInputUtf8.CopyTo(signingInputBytes);
            using KeyPair publicKey = KeyPair.FromPublicKey(issuerPublicKey);
            return publicKey.Verify(signingInputBytes.AsMemory(0, signingInputUtf8.Length), signatureBytes.AsMemory(0, Ed25519SignatureLength));
        }
        catch (ArgumentException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(signatureBytes);
            ArrayPool<byte>.Shared.Return(signingInputBytes);
        }
    }

    /// <summary>Scoped role governing least-privilege subject permissions in issued user JWTs.</summary>
    public enum ScopedRole
    {
        /// <summary>Execution worker restricted to its own <c>ev</c>/<c>worker</c>/<c>fx.host</c>/<c>fx.pool</c>/read-only <c>CAPABILITIES</c> subjects.</summary>
        Worker = 0,

        /// <summary>Interactive client restricted to session RPC and its own live fanout subject.</summary>
        Client = 1,

        /// <summary>Orchestration governor holding exclusive publish permission to agent inbox subjects.</summary>
        Governor = 2,

        /// <summary>Stateless gateway forwarding session, run-input, and MCP tunnel requests.</summary>
        Gateway = 3,
    }

    /// <summary>
    /// Request parameters for issuing a scoped short-lived NATS User JWT.
    /// </summary>
    /// <param name="UserPublicKey">Ephemeral user public NKey (<c>U...</c>).</param>
    /// <param name="Name">Human-readable principal name.</param>
    /// <param name="Role">Scoped permission role.</param>
    /// <param name="WorkerId">Required worker identifier when <paramref name="Role"/> is <see cref="ScopedRole.Worker"/>.</param>
    /// <param name="ClientId">Required client identifier when <paramref name="Role"/> is <see cref="ScopedRole.Client"/>.</param>
    /// <param name="PoolProfile">Optional capability-pool profile token for worker subscriptions.</param>
    /// <param name="PoolOs">Optional capability-pool OS token for worker subscriptions.</param>
    /// <param name="PoolHarness">Optional capability-pool harness token for worker subscriptions.</param>
    /// <param name="Lifetime">Optional token lifetime strictly between 5 and 15 minutes.</param>
    /// <param name="Audience">Optional JWT audience (typically the server public NKey).</param>
    public sealed record ScopedUserRequest(
        string UserPublicKey,
        string Name,
        ScopedRole Role,
        WorkerId? WorkerId = null,
        string? ClientId = null,
        string? PoolProfile = null,
        string? PoolOs = null,
        string? PoolHarness = null,
        TimeSpan? Lifetime = null,
        string? Audience = null);

    /// <summary>
    /// Issued NATS User JWT paired with its effective allow/deny permission summary.
    /// </summary>
    /// <param name="Jwt">Signed NATS User JWT string.</param>
    /// <param name="UserPublicKey">Subject user public NKey.</param>
    /// <param name="IssuerPublicKey">Signing account public NKey.</param>
    /// <param name="Name">Issued user principal name.</param>
    /// <param name="IssuedAt">UTC issuance timestamp.</param>
    /// <param name="ExpiresAt">UTC expiration timestamp.</param>
    /// <param name="PublishAllow">Granted publish subject patterns.</param>
    /// <param name="SubscribeAllow">Granted subscribe subject patterns.</param>
    /// <param name="PublishDeny">Explicitly denied publish subject patterns.</param>
    /// <param name="SubscribeDeny">Explicitly denied subscribe subject patterns.</param>
    public sealed record IssuedUserJwt(
        string Jwt,
        string UserPublicKey,
        string IssuerPublicKey,
        string Name,
        DateTimeOffset IssuedAt,
        DateTimeOffset ExpiresAt,
        IReadOnlyList<string> PublishAllow,
        IReadOnlyList<string> SubscribeAllow,
        IReadOnlyList<string> PublishDeny,
        IReadOnlyList<string> SubscribeDeny);
}
