namespace AgentSdk.Abstractions.Artifacts;

/// <summary>
/// Stored artifact metadata paired with its UTF-8 content payload.
/// </summary>
/// <param name="Metadata">Artifact descriptor.</param>
/// <param name="Content">UTF-8 textual content.</param>
public sealed record ArtifactEntry(ArtifactMetadata Metadata, string Content);
