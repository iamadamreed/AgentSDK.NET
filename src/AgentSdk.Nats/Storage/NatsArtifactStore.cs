using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;
using NATS.Client.ObjectStore;
using NATS.Client.ObjectStore.Models;

namespace AgentSdk.Nats.Storage;

/// <summary>
/// JetStream Object Store-backed <see cref="IArtifactStore"/> with SHA-256 integrity verification
/// on both write and read, plus binary archive helpers for on-demand worker bundle distribution.
/// </summary>
public sealed class NatsArtifactStore : IArtifactStore
{
    private readonly INatsConnection _connection;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
    private readonly IAgentSerializer _serializer;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsArtifactStore"/>.
    /// </summary>
    /// <param name="connection">Active NATS connection.</param>
    /// <param name="provisioner">Fabric provisioner owning Object Store and KV contexts.</param>
    /// <param name="subjects">Subject and bucket naming registry.</param>
    /// <param name="serializer">AOT-safe wire serializer for artifact envelopes and metadata.</param>
    /// <param name="timeProvider">Optional time provider for timestamps.</param>
    public NatsArtifactStore(
        INatsConnection connection,
        NatsFabricProvisioner provisioner,
        SubjectRegistry subjects,
        IAgentSerializer serializer,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(provisioner);
        ArgumentNullException.ThrowIfNull(subjects);
        ArgumentNullException.ThrowIfNull(serializer);

        _connection = connection;
        _provisioner = provisioner;
        _subjects = subjects;
        _serializer = serializer;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<ArtifactMetadata> WriteAsync(
        string scope,
        string name,
        string contentType,
        string content,
        string? createdBy = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentNullException.ThrowIfNull(content);

        byte[] contentBytes = Encoding.UTF8.GetBytes(content);
        string sha256Hex = ComputeSha256Hex(contentBytes);
        string artifactId = $"{scope}:{name}:{sha256Hex[..12]}";

        ArtifactMetadata metadata = new(
            ArtifactId: artifactId,
            Scope: scope,
            Name: name,
            ContentType: contentType,
            Sha256: sha256Hex,
            Bytes: contentBytes.LongLength,
            CreatedBy: createdBy,
            CreatedAtUtc: _timeProvider.GetUtcNow());

        NatsArtifactEnvelope envelope = new(metadata, content);
        byte[] envelopeBytes = _serializer.Serialize(envelope).ToArray();
        string key = BuildArtifactKey(scope, name);

        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        await objectStore.PutAsync(key, envelopeBytes, ct).ConfigureAwait(false);

        INatsKVStore metaStore = await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);
        byte[] metaBytes = _serializer.Serialize(metadata).ToArray();
        await metaStore.PutAsync(key, metaBytes, NatsRawSerializer<byte[]>.Default, ct).ConfigureAwait(false);

        return metadata;
    }

    /// <inheritdoc />
    public async Task<ArtifactEntry?> ReadAsync(
        string scope,
        string name,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        string key = BuildArtifactKey(scope, name);
        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);

        byte[] envelopeBytes;
        try
        {
            envelopeBytes = await objectStore.GetBytesAsync(key, ct).ConfigureAwait(false);
        }
        catch (NatsObjNotFoundException)
        {
            return null;
        }

        NatsArtifactEnvelope envelope = _serializer.Deserialize<NatsArtifactEnvelope>(envelopeBytes);
        string actualSha256 = ComputeSha256Hex(Encoding.UTF8.GetBytes(envelope.Content));
        if (!string.Equals(actualSha256, envelope.Metadata.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new AgentProtocolException(
                $"SHA-256 integrity check failed for artifact '{scope}/{name}': " +
                $"expected '{envelope.Metadata.Sha256}', computed '{actualSha256}'.");
        }

        return new ArtifactEntry(envelope.Metadata, envelope.Content);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ArtifactMetadata>> ListAsync(
        string scope,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);

        string prefix = $"art.{SubjectRegistry.SanitizeToken(scope)}.";
        INatsKVStore metaStore = await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);
        List<ArtifactMetadata> items = [];

        try
        {
            await foreach (string key in metaStore.GetKeysAsync([$"{prefix}>"], cancellationToken: ct).ConfigureAwait(false))
            {
                try
                {
                    NatsKVEntry<byte[]> entry = await metaStore
                        .GetEntryAsync(key, revision: 0, NatsRawSerializer<byte[]>.Default, ct)
                        .ConfigureAwait(false);
                    if (entry.Operation == NatsKVOperation.Put && entry.Value is not null)
                    {
                        ArtifactMetadata metadata = _serializer.Deserialize<ArtifactMetadata>(entry.Value);
                        items.Add(metadata);
                    }
                }
                catch (NatsKVKeyNotFoundException)
                {
                }
                catch (NatsKVKeyDeletedException)
                {
                }
            }
        }
        catch (NatsKVKeyNotFoundException)
        {
            return [];
        }

        items.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return items;
    }

    /// <summary>
    /// Stores a content-addressed binary archive (such as a skill tarball or git bundle) under
    /// <c>archive.&lt;sha256&gt;</c> and returns its lowercase SHA-256 hex digest.
    /// </summary>
    /// <param name="archiveBytes">Raw archive payload bytes.</param>
    /// <param name="description">Optional human-readable object description.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The lowercase SHA-256 hex digest.</returns>
    public async Task<string> PutArchiveAsync(
        ReadOnlyMemory<byte> archiveBytes,
        string? description = null,
        CancellationToken ct = default)
    {
        byte[] bytes = archiveBytes.ToArray();
        string sha256Hex = ComputeSha256Hex(bytes);
        string key = BuildArchiveKey(sha256Hex);

        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(description))
        {
            await objectStore.PutAsync(key, bytes, ct).ConfigureAwait(false);
        }
        else
        {
            ObjectMetadata meta = new()
            {
                Name = key,
                Description = description,
            };
            using MemoryStream stream = new(bytes, writable: false);
            await objectStore.PutAsync(meta, stream, leaveOpen: false, ct).ConfigureAwait(false);
        }

        return sha256Hex;
    }

    /// <summary>
    /// Retrieves a content-addressed binary archive and verifies its SHA-256 digest before returning.
    /// </summary>
    /// <param name="sha256Hex">Expected SHA-256 hex digest.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Verified archive bytes, or <see langword="null"/> if absent.</returns>
    public async Task<byte[]?> GetArchiveAsync(string sha256Hex, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256Hex);
        string normalized = sha256Hex.Trim().ToLowerInvariant();
        string key = BuildArchiveKey(normalized);

        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        byte[] bytes;
        try
        {
            bytes = await objectStore.GetBytesAsync(key, ct).ConfigureAwait(false);
        }
        catch (NatsObjNotFoundException)
        {
            return null;
        }

        string actualSha256 = ComputeSha256Hex(bytes);
        if (!string.Equals(actualSha256, normalized, StringComparison.OrdinalIgnoreCase))
        {
            throw new AgentProtocolException(
                $"SHA-256 integrity check failed for archive '{normalized}': computed '{actualSha256}'.");
        }

        return bytes;
    }

    /// <summary>Gets the underlying NATS connection associated with this store.</summary>
    internal INatsConnection Connection => _connection;

    private static string BuildArtifactKey(string scope, string name) =>
        $"art.{SubjectRegistry.SanitizeToken(scope)}.{SubjectRegistry.SanitizeToken(name)}";

    private static string BuildArchiveKey(string sha256Hex) =>
        $"archive.{SubjectRegistry.SanitizeToken(sha256Hex)}";

    private static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
    {
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }
}
