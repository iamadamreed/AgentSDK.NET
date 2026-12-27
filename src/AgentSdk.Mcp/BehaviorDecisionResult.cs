using System.Text.Json.Serialization;

namespace AgentSdk.Mcp;

/// <summary>Result returned from evaluating a guarded Behavior Tree branch decision.</summary>
/// <param name="Accepted">Indicates whether the cue passed all guards.</param>
/// <param name="NextSummary">Human-readable summary of the resulting active leaf(s) or terminal outcome.</param>
/// <param name="GuardError">Error message explaining why the cue was rejected.</param>
/// <param name="LegalCues">Legal cues available from the current state.</param>
/// <param name="BlueprintExcerpt">Optional blueprint excerpt describing the active decision context.</param>
public sealed record BehaviorDecisionResult(
    [property: JsonPropertyOrder(0)] bool Accepted,
    [property: JsonPropertyOrder(4)] string? NextSummary = null,
    [property: JsonPropertyOrder(2)] string? GuardError = null,
    [property: JsonPropertyOrder(3)] IReadOnlyList<string>? LegalCues = null,
    [property: JsonPropertyOrder(1)] string? BlueprintExcerpt = null);
