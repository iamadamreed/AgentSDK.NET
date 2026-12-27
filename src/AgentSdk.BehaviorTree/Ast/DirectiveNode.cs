namespace AgentSdk.BehaviorTree;

/// <summary>
/// Immediate non-parking control-flow directive node.
/// </summary>
public sealed record DirectiveNode : BehaviorNode
{
    /// <summary>Gets the directive or named node target to execute immediately.</summary>
    public required NextTarget Then { get; init; }

    /// <summary>Gets optional declared counter names spent when executed.</summary>
    public IReadOnlyList<string>? Spends { get; init; }

    /// <summary>Gets an optional gate name marked passed when executed.</summary>
    public string? MarkGatePassed { get; init; }

    /// <summary>Gets a value indicating whether executing clears all previously passed gates.</summary>
    public bool ClearPassedGates { get; init; }

    /// <summary>Gets an optional human-readable reason.</summary>
    public string? Reason { get; init; }
}
