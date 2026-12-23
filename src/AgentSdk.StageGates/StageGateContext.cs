using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.StageGates;

/// <summary>
/// Immutable input context passed to an <see cref="IStageGate"/> during evaluation.
/// </summary>
public sealed record StageGateContext
{
    /// <summary>Gets the optional owning root run identifier.</summary>
    public RunId? RunId { get; init; }

    /// <summary>Gets the optional builder session identifier.</summary>
    public SessionId? SessionId { get; init; }

    /// <summary>Gets the isolated working directory containing the candidate changes.</summary>
    public required string WorkingDirectory { get; init; }

    /// <summary>Gets the harness provider used by the builder session, if known.</summary>
    public AgentProviderId? BuilderProvider { get; init; }

    /// <summary>Gets the optional unified git diff text for the candidate changes.</summary>
    public string? CandidateDiffText { get; init; }

    /// <summary>Gets the relative paths changed in the candidate commit or workspace.</summary>
    public IReadOnlyList<string> ChangedPaths { get; init; } = [];

    /// <summary>Gets the logical scope key used when reading artifacts from <see cref="ArtifactStore"/>.</summary>
    public string? ArtifactScope { get; init; }

    /// <summary>Gets the optional artifact store containing handoff and output artifacts.</summary>
    public IArtifactStore? ArtifactStore { get; init; }

    /// <summary>Gets additional metadata supplied to stage gates.</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; }
        = new Dictionary<string, string>(StringComparer.Ordinal);
}
