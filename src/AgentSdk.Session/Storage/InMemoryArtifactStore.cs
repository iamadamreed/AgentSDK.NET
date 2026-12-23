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

        byte[] utf8Bytes = Encoding.UTF8.GetBytes(content);
        byte[] hashBytes = SHA256.HashData(utf8Bytes);
        string sha256Hex = Convert.ToHexStringLower(hashBytes);
        string artifactId = string.Concat(scope, ":", name, ":", sha256Hex[..12]);

        ArtifactMetadata metadata = new(
            ArtifactId: artifactId,
            Scope: scope,
            Name: name,
            ContentType: contentType,
            Sha256: sha256Hex,
            Bytes: utf8Bytes.LongLength,
            CreatedBy: createdBy,
            CreatedAtUtc: _timeProvider.GetUtcNow());

        ArtifactEntry entry = new(metadata, content);
        ConcurrentDictionary<string, ArtifactEntry> scopeMap = _scopes.GetOrAdd(
            scope,
            static _ => new ConcurrentDictionary<string, ArtifactEntry>(StringComparer.Ordinal));
        scopeMap[name] = entry;

        return Task.FromResult(metadata);
    }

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
