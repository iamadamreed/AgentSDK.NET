using System.Text;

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

    /// <summary>
    /// Streams a payload into <paramref name="scope"/> under <paramref name="name"/> without buffering
    /// the entire payload in memory when supported by the backing store.
    /// </summary>
    /// <param name="scope">Logical run or session scope.</param>
    /// <param name="name">Artifact name.</param>
    /// <param name="contentType">MIME content type.</param>
    /// <param name="contentStream">Readable payload stream (left open by the caller).</param>
    /// <param name="createdBy">Optional producer identity.</param>
    /// <param name="ct">Cancellation token.</param>
    async Task<ArtifactMetadata> PutStreamAsync(
        string scope,
        string name,
        string contentType,
        Stream contentStream,
        string? createdBy = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(contentStream);
        using StreamReader reader = new(
            contentStream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            leaveOpen: true);
        string text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        return await WriteAsync(scope, name, contentType, text, createdBy, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a readable stream over a named artifact in <paramref name="scope"/>, returning <c>null</c> if absent.
    /// </summary>
    /// <param name="scope">Logical run or session scope.</param>
    /// <param name="name">Artifact name.</param>
    /// <param name="ct">Cancellation token.</param>
    async Task<Stream?> OpenReadAsync(
        string scope,
        string name,
        CancellationToken ct = default)
    {
        ArtifactEntry? entry = await ReadAsync(scope, name, ct).ConfigureAwait(false);
        return entry is null ? null : new MemoryStream(Encoding.UTF8.GetBytes(entry.Content), writable: false);
    }
}
