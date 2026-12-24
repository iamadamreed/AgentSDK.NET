using AgentSdk.Abstractions.Artifacts;

namespace AgentSdk.Nats.Serialization;

/// <summary>
/// JSON envelope stored in <c>&lt;P&gt;_ARTIFACTS</c> pairing content-addressed metadata with UTF-8 content.
/// </summary>
/// <param name="Metadata">Artifact descriptor including SHA-256 digest.</param>
/// <param name="Content">UTF-8 textual content.</param>
public sealed record NatsArtifactEnvelope(
    ArtifactMetadata Metadata,
    string Content);
