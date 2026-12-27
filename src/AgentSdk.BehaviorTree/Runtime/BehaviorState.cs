using System.Collections.Frozen;
using System.Text.Json.Serialization;
using AgentSdk.Abstractions.Serialization;

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Immutable, JSON-serializable runtime snapshot of a Behavior Tree execution at <c>0 MB</c> idle RAM.
/// </summary>
public sealed record BehaviorState
{
    /// <summary>Gets the currently active leaf cursors.</summary>
    public IReadOnlyList<ActiveLeafCursor> ActiveLeaves { get; init; } = [];

    /// <summary>Gets the leaf cursors captured when the run was parked.</summary>
    public IReadOnlyList<ActiveLeafCursor> ParkedLeaves { get; init; } = [];

    /// <summary>Gets a value indicating whether the run is currently parked awaiting resume or abort.</summary>
    public bool IsParked { get; init; }

    /// <summary>Gets a value indicating whether the run has reached a terminal state.</summary>
    public bool IsCompleted { get; init; }

    /// <summary>Gets the terminal outcome string when <see cref="IsCompleted"/> is true.</summary>
    public string? TerminalOutcome { get; init; }

    /// <summary>Gets per-composite progress entries keyed by composite scope path.</summary>
    public IReadOnlyDictionary<string, string> CompositeProgress { get; init; } =
        FrozenDictionary<string, string>.Empty;

    /// <summary>Gets accumulated spend counts keyed by declared counter name.</summary>
    public IReadOnlyDictionary<string, int> SpentCounts { get; init; } =
        FrozenDictionary<string, int>.Empty;

    /// <summary>Gets the set of once-only rule keys that have already fired.</summary>
    [JsonConverter(typeof(ReadOnlySetStringJsonConverter))]
    public IReadOnlySet<string> FiredOnce { get; init; } =
        FrozenSet<string>.Empty;

    /// <summary>Gets the set of stage gates that have currently passed without subsequent workspace mutation.</summary>
    [JsonConverter(typeof(ReadOnlySetStringJsonConverter))]
    public IReadOnlySet<string> PassedGates { get; init; } =
        FrozenSet<string>.Empty;

    /// <summary>Gets the set of artifacts known to be present in the run.</summary>
    [JsonConverter(typeof(ReadOnlySetStringJsonConverter))]
    public IReadOnlySet<string> PresentArtifacts { get; init; } =
        FrozenSet<string>.Empty;

    /// <summary>Gets arbitrary string context variables available to guards.</summary>
    public IReadOnlyDictionary<string, string> Variables { get; init; } =
        FrozenDictionary<string, string>.Empty;

    /// <summary>Gets the remaining USD run budget.</summary>
    public decimal RemainingBudgetUsd { get; init; }

    /// <summary>Gets the virtual timestamp in Unix milliseconds of the last accepted event.</summary>
    public long LastUpdatedUnixMs { get; init; }

    /// <summary>Gets the owning flow identifier.</summary>
    public string? FlowId { get; init; }

    /// <summary>Gets the owning flow version.</summary>
    public string? FlowVersion { get; init; }

    /// <summary>Gets the owning flow canonical SHA-256 hash.</summary>
    public string? FlowHash { get; init; }
}
