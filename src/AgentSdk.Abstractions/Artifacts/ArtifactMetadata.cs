namespace AgentSdk.Abstractions.Artifacts;

/// <summary>
/// Content-addressed metadata describing a shared run artifact.
/// </summary>
/// <param name="ArtifactId">Unique artifact identifier.</param>
/// <param name="Scope">Run or session scope identifier.</param>
/// <param name="Name">Logical artifact filename (for example <c>"PLAN.md"</c>).</param>
/// <param name="ContentType">MIME content type.</param>
/// <param name="Sha256">Lowercase hex SHA-256 digest of the UTF-8 payload.</param>
/// <param name="Bytes">Payload length in bytes.</param>
/// <param name="CreatedBy">Optional producer identifier.</param>
/// <param name="CreatedAtUtc">UTC timestamp when stored.</param>
public sealed record ArtifactMetadata(
    string ArtifactId,
    string Scope,
    string Name,
    string ContentType,
    string Sha256,
    long Bytes,
    string? CreatedBy,
    DateTimeOffset CreatedAtUtc);
