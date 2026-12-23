namespace AgentSdk.Capabilities.Skills;

/// <summary>
/// Metadata describing a non-entrypoint file packaged inside a <see cref="SkillPackage"/>.
/// </summary>
/// <param name="RelativePath">Normalized forward-slash relative path inside the skill directory.</param>
/// <param name="IsExecutable">Whether executable permissions (<c>0755</c>) must be set on Unix hosts.</param>
/// <param name="Sha256">Lowercase hex SHA-256 digest of the file bytes.</param>
/// <param name="SizeBytes">File size in bytes.</param>
public sealed record SkillFileEntry(
    string RelativePath,
    bool IsExecutable,
    string Sha256,
    long SizeBytes);
