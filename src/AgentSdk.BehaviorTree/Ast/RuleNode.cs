using System.Diagnostics.CodeAnalysis;

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Guarded event rule mapping a <see cref="CuePattern"/> and optional bounded guard expression to a <see cref="Then"/> target.
/// </summary>
public sealed record RuleNode : BehaviorNode
{
    /// <summary>Gets the cue or alternative cues triggering this rule.</summary>
    [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Matches the declarative Behavior Tree rule schema.")]
    public required CuePattern When { get; init; }

    /// <summary>Gets an optional bounded CEL-shaped guard expression.</summary>
    public string? Guard { get; init; }

    /// <summary>Gets optional declared counter names spent when this rule fires.</summary>
    public IReadOnlyList<string>? Spends { get; init; }

    /// <summary>Gets the optional once-only firing scope.</summary>
    public OnceScope Once { get; init; } = OnceScope.None;

    /// <summary>Gets a value indicating whether the input must carry <c>IsOwner == true</c>.</summary>
    public bool ByOwner { get; init; }

    /// <summary>Gets an optional artifact name that must exist in <c>PresentArtifacts</c>.</summary>
    public string? RequiredArtifact { get; init; }

    /// <summary>Gets optional gate names that must be present in <c>PassedGates</c>.</summary>
    public IReadOnlyList<string>? RequiresGates { get; init; }

    /// <summary>Gets an optional gate name marked passed when this rule fires.</summary>
    public string? MarkGatePassed { get; init; }

    /// <summary>Gets a value indicating whether firing this rule clears all previously passed gates.</summary>
    public bool ClearPassedGates { get; init; }

    /// <summary>Gets an optional USD cost deducted when this rule fires.</summary>
    public decimal? BudgetCostUsd { get; init; }

    /// <summary>Gets the directive or named node target executed when this rule fires.</summary>
    public required NextTarget Then { get; init; }

    /// <summary>Gets an optional human-readable reason string.</summary>
    public string? Reason { get; init; }
}
