using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Persists and restores portable, credential-free session checkpoints across hosts.
/// </summary>
public interface ISessionCheckpointStore
{
    /// <summary>
    /// Stores a checkpoint archive stream for <paramref name="manifest"/> and updates the latest alias atomically.
    /// </summary>
    /// <param name="manifest">Checkpoint metadata.</param>
    /// <param name="archiveStream">Readable stream of the compressed checkpoint archive.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored manifest with finalized digest and object key.</returns>
    Task<SessionCheckpointManifest> SaveAsync(
        SessionCheckpointManifest manifest,
        Stream archiveStream,
        CancellationToken ct = default);

    /// <summary>
    /// Reads the latest checkpoint manifest for <paramref name="sessionId"/>, if one exists.
    /// </summary>
    /// <param name="sessionId">Target session identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The latest manifest, or <see langword="null"/> if none exists.</returns>
    Task<SessionCheckpointManifest?> TryGetLatestManifestAsync(
        SessionId sessionId,
        CancellationToken ct = default);

    /// <summary>
    /// Streams the archive bytes for <paramref name="manifest"/> into <paramref name="destination"/>.
    /// </summary>
    /// <param name="manifest">Target checkpoint manifest.</param>
    /// <param name="destination">Writable destination stream.</param>
    /// <param name="ct">Cancellation token.</param>
    Task DownloadAsync(
        SessionCheckpointManifest manifest,
        Stream destination,
        CancellationToken ct = default);
}
