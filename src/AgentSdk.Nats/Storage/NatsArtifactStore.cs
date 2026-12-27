using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Serialization;
using Microsoft.IO;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;
using NATS.Client.ObjectStore;
using NATS.Client.ObjectStore.Models;

namespace AgentSdk.Nats.Storage;

/// <summary>
/// JetStream Object Store-backed <see cref="IArtifactStore"/> with chunked streaming,
/// SHA-256 integrity verification, link aliases, metadata pre-checks, and binary archive helpers.
/// </summary>
public sealed class NatsArtifactStore : IArtifactStore
{
    /// <summary>
    /// Default Object Store chunk size (512 KiB), safely below the standard 1 MiB NATS <c>max_payload</c>.
    /// </summary>
    public const int DefaultMaxChunkSizeBytes = 512 * 1024;

    private const string FormatMetadataKey = "format";
    private const string RawFormatValue = "raw";
    private const string ContentTypeMetadataKey = "content-type";
    private const string CreatedByMetadataKey = "created-by";

    private readonly INatsConnection _connection;
    private readonly NatsFabricProvisioner _provisioner;
    private readonly SubjectRegistry _subjects;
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
        Serializer = serializer;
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

        (string sha256Hex, long contentByteCount) = ComputeUtf8Sha256HexAndByteCount(content.AsSpan());
        string artifactId = $"{scope}:{name}:{sha256Hex[..12]}";

        ArtifactMetadata metadata = new(
            ArtifactId: artifactId,
            Scope: scope,
            Name: name,
            ContentType: contentType,
            Sha256: sha256Hex,
            Bytes: contentByteCount,
            CreatedBy: createdBy,
            CreatedAtUtc: _timeProvider.GetUtcNow());

        NatsArtifactEnvelope envelope = new(metadata, content);
        ReadOnlyMemory<byte> envelopeBytes = Serializer.Serialize(envelope);
        string key = BuildArtifactKey(scope, name);

        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        await PutMemoryObjectAsync(objectStore, key, description: null, envelopeBytes, ct).ConfigureAwait(false);

        await SaveMetadataAsync(key, metadata, ct).ConfigureAwait(false);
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

        ObjectMetadata? info = await TryGetInfoInternalAsync(objectStore, key, ct).ConfigureAwait(false);
        if (info is null)
        {
            return null;
        }

        if (IsRawFormat(info))
        {
            return await ReadRawArtifactAsEntryAsync(scope, name, key, objectStore, ct).ConfigureAwait(false);
        }

        byte[] envelopeBytes;
        try
        {
            envelopeBytes = await objectStore.GetBytesAsync(key, ct).ConfigureAwait(false);
        }
        catch (NatsObjNotFoundException)
        {
            return null;
        }

        NatsArtifactEnvelope envelope = Serializer.Deserialize<NatsArtifactEnvelope>(envelopeBytes);
        (string actualSha256, _) = ComputeUtf8Sha256HexAndByteCount(envelope.Content.AsSpan());
        if (!string.Equals(actualSha256, envelope.Metadata.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new AgentProtocolException(
                $"SHA-256 integrity check failed for artifact '{scope}/{name}': " +
                $"expected '{envelope.Metadata.Sha256}', computed '{actualSha256}'.");
        }

        return new ArtifactEntry(envelope.Metadata, envelope.Content);
    }

    /// <inheritdoc />
    public async Task<ArtifactMetadata> PutStreamAsync(
        string scope,
        string name,
        string contentType,
        Stream contentStream,
        string? createdBy = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentNullException.ThrowIfNull(contentStream);

        string key = BuildArtifactKey(scope, name);
        Dictionary<string, string> objectMeta = new(StringComparer.Ordinal)
        {
            [FormatMetadataKey] = RawFormatValue,
            [ContentTypeMetadataKey] = contentType,
        };
        if (!string.IsNullOrWhiteSpace(createdBy))
        {
            objectMeta[CreatedByMetadataKey] = createdBy;
        }

        ObjectMetadata objMeta = new()
        {
            Name = key,
            Description = contentType,
            Metadata = objectMeta,
            Options = new MetaDataOptions { MaxChunkSize = DefaultMaxChunkSizeBytes },
        };

        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        string sha256Hex;
        long bytesRead;
        HashingReadStream hashingStream = new(contentStream);
        await using (hashingStream.ConfigureAwait(false))
        {
            await objectStore.PutAsync(objMeta, hashingStream, leaveOpen: true, ct).ConfigureAwait(false);
            sha256Hex = hashingStream.GetFinalSha256Hex();
            bytesRead = hashingStream.BytesRead;
        }

        ArtifactMetadata metadata = new(
            ArtifactId: $"{scope}:{name}:{sha256Hex[..12]}",
            Scope: scope,
            Name: name,
            ContentType: contentType,
            Sha256: sha256Hex,
            Bytes: bytesRead,
            CreatedBy: createdBy,
            CreatedAtUtc: _timeProvider.GetUtcNow());

        await SaveMetadataAsync(key, metadata, ct).ConfigureAwait(false);
        return metadata;
    }

    /// <inheritdoc />
    public async Task<Stream?> OpenReadAsync(
        string scope,
        string name,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        string key = BuildArtifactKey(scope, name);
        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        ObjectMetadata? info = await TryGetInfoInternalAsync(objectStore, key, ct).ConfigureAwait(false);
        if (info is null)
        {
            return null;
        }

        if (!IsRawFormat(info))
        {
            ArtifactEntry? entry = await ReadAsync(scope, name, ct).ConfigureAwait(false);
            return entry is null ? null : new MemoryStream(Encoding.UTF8.GetBytes(entry.Content), writable: false);
        }

        ArtifactMetadata? expectedMeta = await TryGetMetadataAsync(key, ct).ConfigureAwait(false);
        string tempPath = Path.Combine(Path.GetTempPath(), $"agentsdk-art-{Guid.NewGuid():N}.tmp");
        FileStream tempStream = new(
            tempPath,
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            await DownloadObjectWithVerificationAsync(
                objectStore,
                key,
                tempStream,
                expectedMeta?.Sha256,
                maxSizeBytes: null,
                ct).ConfigureAwait(false);
            tempStream.Position = 0;
            return tempStream;
        }
        catch
        {
            await tempStream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ArtifactMetadata>> ListAsync(
        string scope,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);

        string prefix = $"art.{SubjectRegistry.SanitizeToken(scope)}.";
        INatsKVStore metaStore = await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);
        List<(string Key, ulong Revision, ArtifactMetadata Value)> entries = await NatsKvScanHelper
            .ReadAllAsync<ArtifactMetadata>(metaStore, Serializer, [$"{prefix}>"], ct)
            .ConfigureAwait(false);

        List<ArtifactMetadata> items = new(entries.Count);
        foreach ((_, _, ArtifactMetadata metadata) in entries)
        {
            items.Add(metadata);
        }

        items.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return items;
    }

    /// <summary>
    /// Reads object metadata via <c>GetInfoAsync</c> without downloading the object payload.
    /// </summary>
    /// <param name="objectKey">Object key inside <c>&lt;P&gt;_ARTIFACTS</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The object metadata, or <see langword="null"/> if absent.</returns>
    public async Task<ObjectMetadata?> GetObjectInfoAsync(string objectKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectKey);
        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        return await TryGetInfoInternalAsync(objectStore, objectKey, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams an object payload directly into <c>&lt;P&gt;_ARTIFACTS</c> using 512 KiB chunks
    /// and incremental SHA-256 hashing without buffering the full payload in memory.
    /// </summary>
    /// <param name="objectKey">Destination object key.</param>
    /// <param name="source">Readable input stream (left open).</param>
    /// <param name="contentType">Optional MIME content type stored in object metadata.</param>
    /// <param name="description">Optional human-readable object description.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored key, lowercase SHA-256 hex digest, and byte length.</returns>
    public async Task<(string ObjectKey, string Sha256, long SizeBytes)> PutObjectStreamAsync(
        string objectKey,
        Stream source,
        string? contentType = null,
        string? description = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectKey);
        ArgumentNullException.ThrowIfNull(source);

        Dictionary<string, string>? metadata = null;
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [ContentTypeMetadataKey] = contentType,
            };
        }

        ObjectMetadata objMeta = new()
        {
            Name = objectKey,
            Description = description,
            Metadata = metadata,
            Options = new MetaDataOptions { MaxChunkSize = DefaultMaxChunkSizeBytes },
        };

        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        HashingReadStream hashingStream = new(source);
        await using (hashingStream.ConfigureAwait(false))
        {
            await objectStore.PutAsync(objMeta, hashingStream, leaveOpen: true, ct).ConfigureAwait(false);
            return (objectKey, hashingStream.GetFinalSha256Hex(), hashingStream.BytesRead);
        }
    }

    /// <summary>
    /// Pre-checks metadata and size via <c>GetInfoAsync</c>, then streams the object payload
    /// into <paramref name="destination"/> while verifying its SHA-256 digest incrementally.
    /// </summary>
    /// <param name="objectKey">Object key or single-hop link alias.</param>
    /// <param name="destination">Writable output stream (left open).</param>
    /// <param name="expectedSha256">Optional expected lowercase/uppercase SHA-256 hex digest.</param>
    /// <param name="maxSizeBytes">Optional maximum allowed object size checked prior to downloading chunks.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The resolved object metadata.</returns>
    public async Task<ObjectMetadata> DownloadObjectStreamAsync(
        string objectKey,
        Stream destination,
        string? expectedSha256 = null,
        long? maxSizeBytes = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectKey);
        ArgumentNullException.ThrowIfNull(destination);

        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        return await DownloadObjectWithVerificationAsync(
            objectStore,
            objectKey,
            destination,
            expectedSha256,
            maxSizeBytes,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a single-hop Object Store alias link from <paramref name="linkName"/> to <paramref name="targetName"/>,
    /// rejecting link-to-link chains.
    /// </summary>
    /// <param name="linkName">Alias link object key.</param>
    /// <param name="targetName">Existing non-link target object key.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The metadata of the newly created link object.</returns>
    public async Task<ObjectMetadata> AddLinkAsync(
        string linkName,
        string targetName,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(linkName);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetName);

        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        ObjectMetadata targetInfo = await objectStore
            .GetInfoAsync(targetName, showDeleted: false, ct)
            .ConfigureAwait(false);

        if (targetInfo.Options?.Link is not null)
        {
            throw new InvalidOperationException(
                $"Cannot create link '{linkName}' pointing to link '{targetName}': link-to-link chains are rejected.");
        }

        return await objectStore.AddLinkAsync(linkName, targetInfo, ct).ConfigureAwait(false);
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
        string sha256Hex = ComputeSha256Hex(archiveBytes.Span);
        string key = BuildArchiveKey(sha256Hex);

        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        await PutMemoryObjectAsync(objectStore, key, description, archiveBytes, ct).ConfigureAwait(false);

        return sha256Hex;
    }

    /// <summary>
    /// Streams a content-addressed binary archive under <c>archive.&lt;sha256&gt;</c> using 512 KiB chunks
    /// without buffering the entire archive in memory.
    /// </summary>
    /// <param name="archiveStream">Readable archive stream (left open).</param>
    /// <param name="description">Optional human-readable object description.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The lowercase SHA-256 hex digest.</returns>
    public async Task<string> PutArchiveStreamAsync(
        Stream archiveStream,
        string? description = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(archiveStream);

        string tempPath = Path.Combine(Path.GetTempPath(), $"agentsdk-arch-{Guid.NewGuid():N}.tmp");
        try
        {
            string sha256Hex;
            FileStream writeStream = new(
                tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);
            await using (writeStream.ConfigureAwait(false))
            {
                HashingWriteStream hashingWriter = new(writeStream);
                await using (hashingWriter.ConfigureAwait(false))
                {
                    await archiveStream.CopyToAsync(hashingWriter, 81920, ct).ConfigureAwait(false);
                    sha256Hex = hashingWriter.GetFinalSha256Hex();
                }

                writeStream.Position = 0;

                string key = BuildArchiveKey(sha256Hex);
                INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
                ObjectMetadata meta = new()
                {
                    Name = key,
                    Description = description,
                    Options = new MetaDataOptions { MaxChunkSize = DefaultMaxChunkSizeBytes },
                };
                await objectStore.PutAsync(meta, writeStream, leaveOpen: true, ct).ConfigureAwait(false);
            }

            return sha256Hex;
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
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
        RecyclableMemoryStream output = NatsRecyclableStreams.GetStream("nats.artifact.archive");
        await using (output.ConfigureAwait(false))
        {
            try
            {
                await DownloadObjectWithVerificationAsync(
                    objectStore,
                    key,
                    output,
                    normalized,
                    maxSizeBytes: null,
                    ct).ConfigureAwait(false);
            }
            catch (NatsObjNotFoundException)
            {
                return null;
            }

            if (output.Length == 0)
            {
                return [];
            }

            byte[] result = GC.AllocateUninitializedArray<byte>(checked((int)output.Length));
            output.GetReadOnlySequence().CopyTo(result);
            return result;
        }
    }

    /// <summary>
    /// Streams a content-addressed binary archive into <paramref name="destination"/> after checking
    /// metadata via <c>GetInfoAsync</c> and verifying its SHA-256 digest incrementally.
    /// </summary>
    /// <param name="sha256Hex">Expected SHA-256 hex digest.</param>
    /// <param name="destination">Writable output stream (left open).</param>
    /// <param name="maxSizeBytes">Optional maximum allowed size checked before pulling payload chunks.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if found and streamed; <see langword="false"/> if absent.</returns>
    public async Task<bool> DownloadArchiveStreamAsync(
        string sha256Hex,
        Stream destination,
        long? maxSizeBytes = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256Hex);
        ArgumentNullException.ThrowIfNull(destination);

        string normalized = sha256Hex.Trim().ToLowerInvariant();
        string key = BuildArchiveKey(normalized);
        INatsObjStore objectStore = await _provisioner.GetObjectStoreAsync(_subjects.ArtifactsBucket, ct).ConfigureAwait(false);
        try
        {
            await DownloadObjectWithVerificationAsync(
                objectStore,
                key,
                destination,
                normalized,
                maxSizeBytes,
                ct).ConfigureAwait(false);
            return true;
        }
        catch (NatsObjNotFoundException)
        {
            return false;
        }
    }

    /// <summary>Gets the underlying NATS connection associated with this store.</summary>
    internal INatsConnection Connection => _connection;

    /// <summary>Gets the underlying fabric provisioner associated with this store.</summary>
    internal NatsFabricProvisioner Provisioner => _provisioner;

    /// <summary>Gets the subject and bucket naming registry associated with this store.</summary>
    internal SubjectRegistry Subjects => _subjects;

    /// <summary>Gets the serializer associated with this store.</summary>
    internal IAgentSerializer Serializer { get; }

    /// <summary>Gets the time provider associated with this store.</summary>
    internal TimeProvider TimeProvider => _timeProvider;

    private async Task<ArtifactEntry?> ReadRawArtifactAsEntryAsync(
        string scope,
        string name,
        string key,
        INatsObjStore objectStore,
        CancellationToken ct)
    {
        ArtifactMetadata? metadata = await TryGetMetadataAsync(key, ct).ConfigureAwait(false);
        RecyclableMemoryStream ms = NatsRecyclableStreams.GetStream("nats.artifact.read");
        await using (ms.ConfigureAwait(false))
        {
            try
            {
                await DownloadObjectWithVerificationAsync(
                    objectStore,
                    key,
                    ms,
                    metadata?.Sha256,
                    maxSizeBytes: null,
                    ct).ConfigureAwait(false);
            }
            catch (NatsObjNotFoundException)
            {
                return null;
            }

            ReadOnlySequence<byte> sequence = ms.GetReadOnlySequence();
            string content = Encoding.UTF8.GetString(sequence);
            ArtifactMetadata finalMeta;
            if (metadata is not null)
            {
                finalMeta = metadata;
            }
            else
            {
                string sha256Hex = ComputeSha256Hex(sequence);
                finalMeta = new ArtifactMetadata(
                    ArtifactId: $"{scope}:{name}:{sha256Hex[..12]}",
                    Scope: scope,
                    Name: name,
                    ContentType: "application/octet-stream",
                    Sha256: sha256Hex,
                    Bytes: sequence.Length,
                    CreatedBy: null,
                    CreatedAtUtc: _timeProvider.GetUtcNow());
            }

            return new ArtifactEntry(finalMeta, content);
        }
    }

    private async Task SaveMetadataAsync(string key, ArtifactMetadata metadata, CancellationToken ct)
    {
        INatsKVStore metaStore = await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);
        ReadOnlyMemory<byte> metaBytes = Serializer.Serialize(metadata);
        await metaStore.PutAsync(key, metaBytes, NatsRawSerializer<ReadOnlyMemory<byte>>.Default, ct).ConfigureAwait(false);
    }

    private async Task<ArtifactMetadata?> TryGetMetadataAsync(string key, CancellationToken ct)
    {
        INatsKVStore metaStore = await _provisioner.GetKvStoreAsync(_subjects.MetaBucket, ct).ConfigureAwait(false);
        (ArtifactMetadata? metadata, _, _) = await NatsKvCasHelper
            .TryReadEntryAsync<ArtifactMetadata>(metaStore, key, Serializer, ct)
            .ConfigureAwait(false);
        return metadata;
    }

    private static async Task PutMemoryObjectAsync(
        INatsObjStore objectStore,
        string key,
        string? description,
        ReadOnlyMemory<byte> data,
        CancellationToken ct)
    {
        ObjectMetadata meta = new()
        {
            Name = key,
            Description = description,
            Options = new MetaDataOptions { MaxChunkSize = DefaultMaxChunkSizeBytes },
        };
        if (MemoryMarshal.TryGetArray(data, out ArraySegment<byte> segment) && segment.Array is not null)
        {
            using MemoryStream stream = new(segment.Array, segment.Offset, segment.Count, writable: false);
            await objectStore.PutAsync(meta, stream, leaveOpen: false, ct).ConfigureAwait(false);
            return;
        }

        using MemoryStream copyStream = new(data.ToArray(), writable: false);
        await objectStore.PutAsync(meta, copyStream, leaveOpen: false, ct).ConfigureAwait(false);
    }

    private static async Task<ObjectMetadata> DownloadObjectWithVerificationAsync(
        INatsObjStore objectStore,
        string objectKey,
        Stream destination,
        string? expectedSha256,
        long? maxSizeBytes,
        CancellationToken ct)
    {
        ObjectMetadata info = await objectStore.GetInfoAsync(objectKey, showDeleted: false, ct).ConfigureAwait(false);
        ObjectMetadata resolvedInfo = await ResolveSingleHopLinkAsync(objectStore, objectKey, info, ct)
            .ConfigureAwait(false);

        if (maxSizeBytes.HasValue && resolvedInfo.Size > (ulong)Math.Max(0L, maxSizeBytes.Value))
        {
            throw new InvalidDataException(
                $"Object '{objectKey}' size ({resolvedInfo.Size} bytes) exceeds limit ({maxSizeBytes.Value} bytes).");
        }

        HashingWriteStream hashingStream = new(destination);
        ObjectMetadata fetchedMeta;
        string actualSha256;
        await using (hashingStream.ConfigureAwait(false))
        {
            fetchedMeta = await objectStore
                .GetAsync(objectKey, hashingStream, leaveOpen: true, ct)
                .ConfigureAwait(false);
            actualSha256 = hashingStream.GetFinalSha256Hex();
        }
        if (!string.IsNullOrWhiteSpace(expectedSha256)
            && !string.Equals(actualSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new AgentProtocolException(
                $"SHA-256 integrity check failed for object '{objectKey}': " +
                $"expected '{expectedSha256.Trim()}', computed '{actualSha256}'.");
        }

        return fetchedMeta;
    }

    private static async Task<ObjectMetadata> ResolveSingleHopLinkAsync(
        INatsObjStore objectStore,
        string objectKey,
        ObjectMetadata info,
        CancellationToken ct)
    {
        if (info.Options?.Link is not { Name: { Length: > 0 } linkTarget })
        {
            return info;
        }

        ObjectMetadata targetInfo = await objectStore
            .GetInfoAsync(linkTarget, showDeleted: false, ct)
            .ConfigureAwait(false);
        if (targetInfo.Options?.Link is not null)
        {
            throw new InvalidOperationException(
                $"Object link '{objectKey}' points to another link '{linkTarget}': link-to-link chains are rejected.");
        }

        return targetInfo;
    }

    private static async Task<ObjectMetadata?> TryGetInfoInternalAsync(
        INatsObjStore objectStore,
        string key,
        CancellationToken ct)
    {
        try
        {
            return await objectStore.GetInfoAsync(key, showDeleted: false, ct).ConfigureAwait(false);
        }
        catch (NatsObjNotFoundException)
        {
            return null;
        }
    }

    private static bool IsRawFormat(ObjectMetadata info) =>
        info.Metadata is not null
        && info.Metadata.TryGetValue(FormatMetadataKey, out string? format)
        && string.Equals(format, RawFormatValue, StringComparison.Ordinal);

    private static string BuildArtifactKey(string scope, string name) =>
        $"art.{SubjectRegistry.SanitizeToken(scope)}.{SubjectRegistry.SanitizeToken(name)}";

    private static string BuildArchiveKey(string sha256Hex) =>
        $"archive.{SubjectRegistry.SanitizeToken(sha256Hex)}";

    internal static (string Sha256Hex, long ByteCount) ComputeUtf8Sha256HexAndByteCount(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return (ComputeSha256Hex([]), 0L);
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (maxBytes <= 512)
        {
            Span<byte> stackBuffer = stackalloc byte[512];
            int written = Encoding.UTF8.GetBytes(text, stackBuffer);
            return (ComputeSha256Hex(stackBuffer[..written]), written);
        }

        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] chunk = ArrayPool<byte>.Shared.Rent(4096);
        long totalBytes = 0;
        try
        {
            Encoder encoder = Encoding.UTF8.GetEncoder();
            ReadOnlySpan<char> remaining = text;
            while (!remaining.IsEmpty)
            {
                encoder.Convert(remaining, chunk, flush: false, out int charsUsed, out int bytesUsed, out _);
                if (bytesUsed > 0)
                {
                    hasher.AppendData(chunk.AsSpan(0, bytesUsed));
                    totalBytes += bytesUsed;
                }

                remaining = remaining[charsUsed..];
            }

            bool completed;
            do
            {
                encoder.Convert([], chunk, flush: true, out _, out int bytesUsed, out completed);
                if (bytesUsed > 0)
                {
                    hasher.AppendData(chunk.AsSpan(0, bytesUsed));
                    totalBytes += bytesUsed;
                }
            }
            while (!completed);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        hasher.GetHashAndReset(hash);
        return (Convert.ToHexStringLower(hash), totalBytes);
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash);
    }

    private static string ComputeSha256Hex(in ReadOnlySequence<byte> sequence)
    {
        if (sequence.IsSingleSegment)
        {
            return ComputeSha256Hex(sequence.FirstSpan);
        }

        using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (ReadOnlyMemory<byte> segment in sequence)
        {
            hasher.AppendData(segment.Span);
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        hasher.GetHashAndReset(hash);
        return Convert.ToHexStringLower(hash);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
