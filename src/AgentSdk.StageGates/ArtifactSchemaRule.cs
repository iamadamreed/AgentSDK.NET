namespace AgentSdk.StageGates;

/// <summary>
/// Defines existence and declarative JSON Schema validation rules for a named artifact.
/// </summary>
public sealed record ArtifactSchemaRule
{
    /// <summary>Gets the artifact name inside the store scope (for example <c>"PLAN.md"</c> or <c>"FINDINGS.json"</c>).</summary>
    public required string ArtifactName { get; init; }

    /// <summary>Gets a value indicating whether the artifact must exist in the store.</summary>
    public bool Required { get; init; } = true;

    /// <summary>Gets an optional declarative JSON Schema document used to validate JSON artifact payloads.</summary>
    public string? JsonSchema { get; init; }
}
