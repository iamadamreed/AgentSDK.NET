namespace AgentSdk.BehaviorTree;

/// <summary>
/// Leaf node dispatching an agent turn (<c>spawn</c>, <c>resume</c>, or <c>fork</c>) and parking at <c>0 MB</c> RAM.
/// </summary>
public sealed record AgentNode : BehaviorNode
{
    /// <summary>Gets the canonical agent package slug.</summary>
    public required string AgentSlug { get; init; }

    /// <summary>Gets the session execution mode (<c>"spawn"</c>, <c>"resume"</c>, or <c>"fork"</c>).</summary>
    public string SessionMode { get; init; } = "spawn";

    /// <summary>Gets an optional prompt template override.</summary>
    public string? PromptTemplate { get; init; }

    /// <summary>Gets a value indicating whether this agent may modify workspace files, automatically tainting prior verification gates.</summary>
    public bool MutatesWorkspace { get; init; }

    /// <summary>Gets optional artifact names recorded when this agent completes.</summary>
    public IReadOnlyList<string>? ProducesArtifacts { get; init; }

    /// <summary>Gets optional stage gate names that must have passed prior to entering this agent.</summary>
    public IReadOnlyList<string>? RequiresGates { get; init; }

    /// <summary>Gets the cue resolving this agent leaf as succeeded.</summary>
    public string DoneCue { get; init; } = "work.ok";

    /// <summary>Gets the optional cue resolving this agent leaf as failed.</summary>
    public string? FailCue { get; init; } = "work.fail";

    /// <summary>Gets an optional counter name spent on failure.</summary>
    public string? SpendOnFail { get; init; }

    /// <summary>Gets an optional target executed on failure.</summary>
    public NextTarget? OnFail { get; init; }

    /// <summary>Gets optional distributed placement constraints propagated on <see cref="SpawnAgentEffect"/>.</summary>
    public NodePlacementSpec? Placement { get; init; }
}
