using System.Buffers;
using System.Buffers.Text;
using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.WorkQueue.Governance;

/// <summary>
/// HMAC-SHA256-authenticated capability token binding a hop-count reset grant to a specific
/// <see cref="RootRunId"/>, <see cref="SessionId"/>, <see cref="Issuer"/>, and expiration timestamp.
/// </summary>
/// <param name="RootRunId">Identifier of the root run permitted to reset hop counts.</param>
/// <param name="SessionId">Identifier of the session permitted to reset hop counts.</param>
/// <param name="Issuer">Authenticated issuer identifier (for example <c>"human"</c> or <c>"stage"</c>).</param>
/// <param name="ExpiresAtUtc">UTC expiration instant after which the token is rejected.</param>
/// <param name="Signature">Base64url-encoded HMAC-SHA256 signature over the canonical token payload.</param>
public sealed record GovernanceAuthToken(
    RunId RootRunId,
    SessionId SessionId,
    string Issuer,
    DateTimeOffset ExpiresAtUtc,
    string Signature)
{
    /// <summary>Minimum required signing key length in bytes.</summary>
    public const int MinimumSigningKeyBytes = 16;

    /// <summary>Canonical issuer identifier for authenticated human replies.</summary>
    public const string HumanIssuer = "human";

    /// <summary>Canonical issuer identifier for Behavior Tree stage transitions.</summary>
    public const string StageIssuer = "stage";

    /// <summary>Canonical issuer identifier for Behavior Tree engine transitions.</summary>
    public const string BehaviorTreeIssuer = "behavior_tree";

    /// <summary>Default set of issuers permitted to authorize hop-count resets.</summary>
    public static readonly IReadOnlySet<string> DefaultAuthorizedIssuers =
        new[]
        {
            HumanIssuer,
            StageIssuer,
            BehaviorTreeIssuer,
        }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Issues a signed <see cref="GovernanceAuthToken"/> bound to <paramref name="rootRunId"/>,
    /// <paramref name="sessionId"/>, <paramref name="issuer"/>, and <paramref name="expiresAtUtc"/>.
    /// </summary>
    /// <param name="rootRunId">Root run identifier bound into the token.</param>
    /// <param name="sessionId">Session identifier bound into the token.</param>
    /// <param name="issuer">Authenticated issuer identifier.</param>
    /// <param name="expiresAtUtc">UTC expiration timestamp.</param>
    /// <param name="signingKey">HMAC signing key (at least <see cref="MinimumSigningKeyBytes"/> bytes).</param>
    /// <returns>The signed <see cref="GovernanceAuthToken"/>.</returns>
    public static GovernanceAuthToken Issue(
        RunId rootRunId,
        SessionId sessionId,
        string issuer,
        DateTimeOffset expiresAtUtc,
        ReadOnlySpan<byte> signingKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ValidateSigningKey(signingKey);

        Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        ComputeSignatureBytes(rootRunId, sessionId, issuer, expiresAtUtc, signingKey, mac);
        return new GovernanceAuthToken(
            rootRunId,
            sessionId,
            issuer,
            expiresAtUtc,
            Base64Url.EncodeToString(mac));
    }

    /// <summary>
    /// Verifies that this token is well-formed, issued by an authorized issuer, unexpired, bound to
    /// <paramref name="expectedRootRunId"/> and <paramref name="expectedSessionId"/>, and carries a valid
    /// HMAC-SHA256 signature computed with <paramref name="signingKey"/>.
    /// </summary>
    /// <param name="expectedRootRunId">Expected root run identifier.</param>
    /// <param name="expectedSessionId">Expected session identifier.</param>
    /// <param name="signingKey">HMAC signing key used to validate the signature.</param>
    /// <param name="nowUtc">Current UTC timestamp for expiration enforcement.</param>
    /// <param name="failureReason">Diagnostic reason when verification fails; otherwise <see langword="null"/>.</param>
    /// <param name="allowedIssuers">Optional issuer allowlist; defaults to <see cref="DefaultAuthorizedIssuers"/>.</param>
    /// <returns><see langword="true"/> when verification succeeds; otherwise <see langword="false"/>.</returns>
    public bool TryVerify(
        RunId expectedRootRunId,
        SessionId expectedSessionId,
        ReadOnlySpan<byte> signingKey,
        DateTimeOffset nowUtc,
        out string? failureReason,
        IReadOnlySet<string>? allowedIssuers = null)
    {
        if (signingKey.Length < MinimumSigningKeyBytes)
        {
            failureReason = "Signing key is missing or shorter than the minimum required length.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(Issuer) || string.IsNullOrWhiteSpace(Signature))
        {
            failureReason = "Governance auth token issuer or signature is empty.";
            return false;
        }

        IReadOnlySet<string> issuers = allowedIssuers ?? DefaultAuthorizedIssuers;
        if (!issuers.Contains(Issuer))
        {
            failureReason = $"Governance auth token issuer '{Issuer}' is not authorized.";
            return false;
        }

        if (RootRunId != expectedRootRunId)
        {
            failureReason = $"Governance auth token root run '{RootRunId}' does not match expected '{expectedRootRunId}'.";
            return false;
        }

        if (SessionId != expectedSessionId)
        {
            failureReason = $"Governance auth token session '{SessionId}' does not match expected '{expectedSessionId}'.";
            return false;
        }

        if (nowUtc > ExpiresAtUtc)
        {
            failureReason = "Governance auth token has expired.";
            return false;
        }

        return VerifySignature(expectedRootRunId, expectedSessionId, signingKey, out failureReason);
    }

    private bool VerifySignature(
        RunId expectedRootRunId,
        SessionId expectedSessionId,
        ReadOnlySpan<byte> signingKey,
        out string? failureReason)
    {
        Span<byte> provided = stackalloc byte[HMACSHA256.HashSizeInBytes];
        OperationStatus status = Base64Url.DecodeFromChars(Signature.AsSpan(), provided, out _, out int bytesWritten);
        if (status == OperationStatus.InvalidData)
        {
            failureReason = "Governance auth token signature encoding is invalid.";
            return false;
        }

        if (status != OperationStatus.Done)
        {
            if (!Base64Url.IsValid(Signature.AsSpan()))
            {
                failureReason = "Governance auth token signature encoding is invalid.";
                return false;
            }

            failureReason = "Governance auth token signature verification failed.";
            return false;
        }

        if (bytesWritten != HMACSHA256.HashSizeInBytes)
        {
            failureReason = "Governance auth token signature verification failed.";
            return false;
        }

        Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
        ComputeSignatureBytes(expectedRootRunId, expectedSessionId, Issuer, ExpiresAtUtc, signingKey, expected);
        if (!CryptographicOperations.FixedTimeEquals(provided, expected))
        {
            failureReason = "Governance auth token signature verification failed.";
            return false;
        }

        failureReason = null;
        return true;
    }

    private static void ComputeSignatureBytes(
        RunId rootRunId,
        SessionId sessionId,
        string issuer,
        DateTimeOffset expiresAtUtc,
        ReadOnlySpan<byte> signingKey,
        Span<byte> destination)
    {
        string runValue = rootRunId.Value ?? string.Empty;
        string sessionValue = sessionId.Value ?? string.Empty;

        Span<byte> stackBuffer = stackalloc byte[512];
        if (TryWriteCanonicalUtf8(stackBuffer, runValue, sessionValue, issuer, expiresAtUtc.UtcTicks, out int written))
        {
            _ = HMACSHA256.TryHashData(signingKey, stackBuffer[..written], destination, out _);
            return;
        }

        int maxBytes = 64
            + Encoding.UTF8.GetMaxByteCount(runValue.Length)
            + Encoding.UTF8.GetMaxByteCount(sessionValue.Length)
            + Encoding.UTF8.GetMaxByteCount(issuer.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            if (!TryWriteCanonicalUtf8(rented, runValue, sessionValue, issuer, expiresAtUtc.UtcTicks, out written))
            {
                throw new InvalidOperationException("Failed to format canonical governance token payload.");
            }

            _ = HMACSHA256.TryHashData(signingKey, rented.AsSpan(0, written), destination, out _);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryWriteCanonicalUtf8(
        Span<byte> buffer,
        string runValue,
        string sessionValue,
        string issuer,
        long utcTicks,
        out int bytesWritten) =>
        Utf8.TryWrite(
            buffer,
            CultureInfo.InvariantCulture,
            $"v1|{runValue.Length}:{runValue}|{sessionValue.Length}:{sessionValue}|{issuer.Length}:{issuer}|{utcTicks}",
            out bytesWritten);

    private static void ValidateSigningKey(ReadOnlySpan<byte> signingKey)
    {
        if (signingKey.Length < MinimumSigningKeyBytes)
        {
            throw new ArgumentException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Signing key must be at least {MinimumSigningKeyBytes} bytes."),
                nameof(signingKey));
        }
    }
}
