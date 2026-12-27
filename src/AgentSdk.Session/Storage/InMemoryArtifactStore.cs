using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Artifacts;

namespace AgentSdk.Session.Storage;

/// <summary>
/// In-memory content-addressed <see cref="IArtifactStore"/> using SHA-256 digests.
/// </summary>
public sealed class InMemoryArtifactStore : IArtifactStore
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ArtifactEntry>> _scopes =
        new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="InMemoryArtifactStore"/>.
    /// </summary>
    /// <param name="timeProvider">Optional time provider for timestamps.</param>
    public InMemoryArtifactStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public Task<ArtifactMetadata> WriteAsync(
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
        ct.ThrowIfCancellationRequested();

        string sha256Hex = ComputeSha256Hex(content, out int byteCount);
        string artifactId = FormatArtifactId(scope, name, sha256Hex);

        ArtifactMetadata metadata = new(
            ArtifactId: artifactId,
            Scope: scope,
            Name: name,
            ContentType: contentType,
            Sha256: sha256Hex,
            Bytes: byteCount,
            CreatedBy: createdBy,
            CreatedAtUtc: _timeProvider.GetUtcNow());

        ArtifactEntry entry = new(metadata, content);
        ConcurrentDictionary<string, ArtifactEntry> scopeMap = _scopes.GetOrAdd(
            scope,
            static _ => new ConcurrentDictionary<string, ArtifactEntry>(StringComparer.Ordinal));
        scopeMap[name] = entry;

        return Task.FromResult(metadata);
    }

    private static string ComputeSha256Hex(string content, out int byteCount)
    {
        Span<byte> hashBytes = stackalloc byte[32];
        int maxBytes = Encoding.UTF8.GetMaxByteCount(content.Length);
        if (maxBytes <= 512)
        {
            Span<byte> utf8Buf = stackalloc byte[512];
            byteCount = Encoding.UTF8.GetBytes(content, utf8Buf);
            SHA256.HashData(utf8Buf[..byteCount], hashBytes);
            return Convert.ToHexStringLower(hashBytes);
        }

        int exactBytes = Encoding.UTF8.GetByteCount(content);
        byte[] rented = ArrayPool<byte>.Shared.Rent(exactBytes);
        try
        {
            byteCount = Encoding.UTF8.GetBytes(content, rented);
            SHA256.HashData(rented.AsSpan(0, byteCount), hashBytes);
            return Convert.ToHexStringLower(hashBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string FormatArtifactId(string scope, string name, string sha256Hex) =>
        string.Create(
            scope.Length + 1 + name.Length + 1 + 12,
            (scope, name, sha256Hex),
            static (span, state) =>
            {
                int pos = 0;
                state.scope.AsSpan().CopyTo(span);
                pos += state.scope.Length;
                span[pos++] = ':';
                state.name.AsSpan().CopyTo(span[pos..]);
                pos += state.name.Length;
                span[pos++] = ':';
                state.sha256Hex.AsSpan(0, 12).CopyTo(span[pos..]);
            });

    /// <inheritdoc />
    public Task<ArtifactEntry?> ReadAsync(string scope, string name, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ct.ThrowIfCancellationRequested();

        if (_scopes.TryGetValue(scope, out ConcurrentDictionary<string, ArtifactEntry>? scopeMap)
            && scopeMap.TryGetValue(name, out ArtifactEntry? entry))
        {
            return Task.FromResult<ArtifactEntry?>(entry);
        }

        return Task.FromResult<ArtifactEntry?>(null);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ArtifactMetadata>> ListAsync(string scope, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ct.ThrowIfCancellationRequested();

        if (!_scopes.TryGetValue(scope, out ConcurrentDictionary<string, ArtifactEntry>? scopeMap))
        {
            return Task.FromResult<IReadOnlyList<ArtifactMetadata>>([]);
        }

        List<ArtifactMetadata> items = new(scopeMap.Count);
        foreach (ArtifactEntry entry in scopeMap.Values)
        {
            items.Add(entry.Metadata);
        }

        items.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return Task.FromResult<IReadOnlyList<ArtifactMetadata>>(items);
    }
}
