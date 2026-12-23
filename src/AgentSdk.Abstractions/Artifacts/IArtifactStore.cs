namespace AgentSdk.Abstractions.Artifacts;

/// <summary>
/// Stores and retrieves structured cross-model handoff artifacts scoped to a run or session.
/// </summary>
public interface IArtifactStore
{
    /// <summary>Writes or replaces a named artifact within <paramref name="scope"/>.</summary>
    /// <param name="scope">Logical run or session scope.</param>
    /// <param name="name">Artifact name (for example <c>"BRIEF.md"</c>).</param>
    /// <param name="contentType">MIME content type.</param>
    /// <param name="content">UTF-8 payload.</param>
    /// <param name="createdBy">Optional producer identity.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ArtifactMetadata> WriteAsync(
        string scope,
        string name,
        string contentType,
        string content,
        string? createdBy = null,
        CancellationToken ct = default);

    /// <summary>Reads a named artifact from <paramref name="scope"/>, returning <c>null</c> if absent.</summary>
    /// <param name="scope">Logical run or session scope.</param>
    /// <param name="name">Artifact name.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ArtifactEntry?> ReadAsync(
        string scope,
        string name,
        CancellationToken ct = default);

    /// <summary>Lists all artifacts stored under <paramref name="scope"/> in deterministic name order.</summary>
    /// <param name="scope">Logical run or session scope.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IReadOnlyList<ArtifactMetadata>> ListAsync(
        string scope,
        CancellationToken ct = default);
}
