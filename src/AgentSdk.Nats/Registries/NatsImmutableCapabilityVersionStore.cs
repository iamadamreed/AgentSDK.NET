using System.Security.Cryptography;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Nats.Fabric;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace AgentSdk.Nats.Registries;

/// <summary>
/// Content-addressed immutable capability version store (<c>pbver</c>) backed by the
/// <c>&lt;P&gt;_CAP_VERSIONS</c> JetStream stream enforcing <c>MaxMsgsPerSubject = 1</c>,
/// <c>DiscardNewPerSubject = true</c>, <c>DenyDelete = true</c>, and <c>DenyPurge = true</c>.
/// </summary>
public sealed class NatsImmutableCapabilityVersionStore
{
    private const int StreamNotFoundHttpCode = 404;
    private const int Sha256HexLength = 64;
    private const string Sha256Header = "pbver-sha256";
    private const string KindHeader = "pbver-kind";
    private const string ContentTypeHeader = "content-type";

    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsImmutableCapabilityVersionStore"/>.
    /// </summary>
    /// <param name="provisioner">Fabric provisioner owning the JetStream context and stream spec builder.</param>
    /// <param name="subjects">Subject and stream naming registry.</param>
    public NatsImmutableCapabilityVersionStore(
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects)
    {
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);

        _provisioner = provisioner;
        _subjects = subjects;
    }

    /// <summary>Gets the backing immutable stream name (<c>&lt;P&gt;_CAP_VERSIONS</c>).</summary>
    public string StreamName => _subjects.CapVersionsStream;

    /// <summary>
    /// Computes the lowercase SHA-256 hex digest (<c>pbver</c> key) for <paramref name="payload"/>.
    /// </summary>
    /// <param name="payload">Capability payload bytes.</param>
    /// <returns>64-character lowercase hexadecimal SHA-256 digest.</returns>
    public static string ComputeDigest(ReadOnlySpan<byte> payload)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(payload, hash);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Builds the content-addressed JetStream subject for <paramref name="kind"/> and <paramref name="sha256Hex"/>.
    /// </summary>
    /// <param name="kind">Capability kind token (for example <c>"agent"</c>, <c>"skill"</c>, or <c>"mcp"</c>).</param>
    /// <param name="sha256Hex">64-character hexadecimal SHA-256 digest.</param>
    /// <returns>The immutable <c>pbver</c> subject string.</returns>
    public string BuildVersionSubject(string kind, string sha256Hex)
    {
        string normalizedKind = NormalizeKind(kind);
        string normalizedDigest = NormalizeDigest(sha256Hex);
        return $"{_subjects.SubjectPrefix}.capver.{normalizedKind}.{normalizedDigest}";
    }

    /// <summary>
    /// Validates and ensures the <c>&lt;P&gt;_CAP_VERSIONS</c> stream exists with strict immutability invariants.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The provisioned JetStream stream handle.</returns>
    public async Task<INatsJSStream> EnsureStreamAsync(CancellationToken ct = default)
    {
        StreamSpec spec = _provisioner.BuildCapVersionsStreamSpec();
        VerifySpecImmutability(spec);

        try
        {
            INatsJSStream stream = await _provisioner.JetStream
                .CreateOrUpdateStreamAsync(spec.ToStreamConfig(), ct)
                .ConfigureAwait(false);
            VerifyConfigImmutability(stream.Info.Config);
            return stream;
        }
        catch (NatsJSApiException ex)
        {
            throw new FabricUnavailableException(
                $"Failed to provision immutable capability version stream '{spec.Name}': {ex.Message}",
                ex);
        }
    }

    /// <summary>
    /// Stores <paramref name="payload"/> under its SHA-256 content-addressed subject.
    /// Re-storing identical content is idempotent; attempting to overwrite an existing subject
    /// with different content is rejected.
    /// </summary>
    /// <param name="kind">Capability kind token (for example <c>"agent"</c>, <c>"skill"</c>, or <c>"mcp"</c>).</param>
    /// <param name="payload">Non-empty raw capability payload bytes.</param>
    /// <param name="contentType">Optional MIME content type stored in message headers.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The lowercase SHA-256 hex digest identifying the immutable version.</returns>
    public async Task<string> PutAsync(
        string kind,
        ReadOnlyMemory<byte> payload,
        string? contentType = null,
        CancellationToken ct = default)
    {
        string normalizedKind = NormalizeKind(kind);
        if (payload.IsEmpty)
        {
            throw new ArgumentException("Capability version payload must not be empty.", nameof(payload));
        }

        _ = await EnsureStreamAsync(ct).ConfigureAwait(false);

        string digest = ComputeDigest(payload.Span);
        string subject = $"{_subjects.SubjectPrefix}.capver.{normalizedKind}.{digest}";
        NatsHeaders headers = BuildHeaders(normalizedKind, digest, contentType);
        NatsJSPubOpts opts = new() { MsgId = $"{normalizedKind}:{digest}" };

        try
        {
            PubAckResponse ack = await _provisioner.JetStream
                .PublishAsync(subject, payload, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, opts, headers, ct)
                .ConfigureAwait(false);
            if (ack.Error is not null)
            {
                return await HandleRejectedWriteAsync(normalizedKind, digest, payload, ack.Error, ct)
                    .ConfigureAwait(false);
            }

            if (ack.Duplicate)
            {
                return digest;
            }

            ack.EnsureSuccess();
            return digest;
        }
        catch (NatsJSApiException ex)
        {
            return await HandleRejectedWriteAsync(normalizedKind, digest, payload, ex.Error, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Retrieves and integrity-verifies the immutable capability version bytes for <paramref name="sha256Hex"/>.
    /// </summary>
    /// <param name="kind">Capability kind token.</param>
    /// <param name="sha256Hex">64-character hexadecimal SHA-256 digest.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The verified payload bytes, or <see langword="null"/> if not found.</returns>
    public async Task<byte[]?> GetAsync(string kind, string sha256Hex, CancellationToken ct = default)
    {
        string normalizedKind = NormalizeKind(kind);
        string normalizedDigest = NormalizeDigest(sha256Hex);
        INatsJSStream? stream = await TryGetStreamAsync(ct).ConfigureAwait(false);
        if (stream is null)
        {
            return null;
        }

        string subject = $"{_subjects.SubjectPrefix}.capver.{normalizedKind}.{normalizedDigest}";
        NatsMsg<byte[]> msg = await stream
            .GetDirectAsync(
                new StreamMsgGetRequest { LastBySubj = subject },
                NatsRawSerializer<byte[]>.Default,
                ct)
            .ConfigureAwait(false);

        if (msg.Headers?.Code == StreamNotFoundHttpCode || msg.Data is not { Length: > 0 } data)
        {
            return null;
        }

        if (msg.Headers?.Code is >= 400)
        {
            throw new FabricUnavailableException(
                $"DirectGet on '{StreamName}' failed for '{subject}': {msg.Headers.Code} {msg.Headers.MessageText}.");
        }

        string actualDigest = ComputeDigest(data);
        if (!string.Equals(actualDigest, normalizedDigest, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Integrity check failed for '{subject}': expected SHA-256 '{normalizedDigest}', got '{actualDigest}'.");
        }

        return data;
    }

    /// <summary>
    /// Returns <see langword="true"/> when the specified immutable capability version exists and passes integrity verification.
    /// </summary>
    /// <param name="kind">Capability kind token.</param>
    /// <param name="sha256Hex">64-character hexadecimal SHA-256 digest.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> ExistsAsync(string kind, string sha256Hex, CancellationToken ct = default) =>
        (await GetAsync(kind, sha256Hex, ct).ConfigureAwait(false)) is not null;

    /// <summary>
    /// Returns the live <see cref="StreamInfo"/> for <c>&lt;P&gt;_CAP_VERSIONS</c>, or <see langword="null"/> if not provisioned.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<StreamInfo?> GetStreamInfoAsync(CancellationToken ct = default)
    {
        INatsJSStream? stream = await TryGetStreamAsync(ct).ConfigureAwait(false);
        return stream?.Info;
    }

    /// <summary>
    /// Verifies that <paramref name="spec"/> enforces all <c>pbver</c> immutability invariants.
    /// </summary>
    /// <param name="spec">Stream specification to validate.</param>
    public static void VerifySpecImmutability(StreamSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        spec.Validate();

        if (spec.MaxMsgsPerSubject != 1
            || !spec.DiscardNewPerSubject
            || !spec.DenyDelete
            || !spec.DenyPurge)
        {
            throw new InvalidOperationException(
                $"StreamSpec '{spec.Name}' must enforce MaxMsgsPerSubject=1, DiscardNewPerSubject=true, " +
                "DenyDelete=true, and DenyPurge=true for immutable capability versions.");
        }
    }

    /// <summary>
    /// Verifies that a provisioned JetStream <see cref="StreamConfig"/> enforces all <c>pbver</c> immutability invariants.
    /// </summary>
    /// <param name="config">Provisioned stream configuration to validate.</param>
    public static void VerifyConfigImmutability(StreamConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (config.MaxMsgsPerSubject != 1
            || !config.DiscardNewPerSubject
            || !config.DenyDelete
            || !config.DenyPurge)
        {
            throw new InvalidOperationException(
                $"Stream '{config.Name}' violates pbver immutability invariants " +
                $"(MaxMsgsPerSubject={config.MaxMsgsPerSubject}, DiscardNewPerSubject={config.DiscardNewPerSubject}, " +
                $"DenyDelete={config.DenyDelete}, DenyPurge={config.DenyPurge}).");
        }
    }

    private async Task<string> HandleRejectedWriteAsync(
        string normalizedKind,
        string digest,
        ReadOnlyMemory<byte> payload,
        ApiError error,
        CancellationToken ct)
    {
        byte[]? existing = await GetAsync(normalizedKind, digest, ct).ConfigureAwait(false);
        if (existing is not null && existing.AsSpan().SequenceEqual(payload.Span))
        {
            return digest;
        }

        throw new InvalidOperationException(
            $"Immutable capability version '{normalizedKind}:{digest}' rejected overwrite: " +
            $"HTTP {error.Code} (err_code={error.ErrCode}) {error.Description}.");
    }

    private async Task<INatsJSStream?> TryGetStreamAsync(CancellationToken ct)
    {
        try
        {
            return await _provisioner.JetStream
                .GetStreamAsync(StreamName, request: null, ct)
                .ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == StreamNotFoundHttpCode)
        {
            return null;
        }
    }

    private static NatsHeaders BuildHeaders(string kind, string digest, string? contentType)
    {
        NatsHeaders headers = new()
        {
            [KindHeader] = kind,
            [Sha256Header] = digest,
        };
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            headers[ContentTypeHeader] = contentType;
        }

        return headers;
    }

    private static string NormalizeKind(string kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        return SubjectRegistry.SanitizeToken(kind.Trim().ToLowerInvariant());
    }

    private static string NormalizeDigest(string sha256Hex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256Hex);
        string trimmed = sha256Hex.Trim();
        if (trimmed.Length != Sha256HexLength || !IsHexString(trimmed))
        {
            throw new ArgumentException(
                $"Capability version digest must be a {Sha256HexLength}-character hexadecimal SHA-256 string.",
                nameof(sha256Hex));
        }

        return trimmed.ToLowerInvariant();
    }

    private static bool IsHexString(string value)
    {
        foreach (char ch in value)
        {
            bool isHex = ch is >= '0' and <= '9'
                || ch is >= 'a' and <= 'f'
                || ch is >= 'A' and <= 'F';
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }
}
