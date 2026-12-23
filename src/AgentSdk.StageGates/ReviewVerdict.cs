namespace AgentSdk.StageGates;

/// <summary>
/// Structured verdict returned by an independent cross-model reviewer session.
/// </summary>
public sealed record ReviewVerdict
{
    /// <summary>Gets a value indicating whether the reviewer approved the candidate changes.</summary>
    public required bool Approved { get; init; }

    /// <summary>Gets an optional concise summary explaining the review verdict.</summary>
    public string? Summary { get; init; }

    /// <summary>Gets any structured review findings emitted by the reviewer.</summary>
    public IReadOnlyList<GateFinding> Findings { get; init; } = [];
}
