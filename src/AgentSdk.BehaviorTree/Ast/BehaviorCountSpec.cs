namespace AgentSdk.BehaviorTree;

/// <summary>
/// Bounded counter declaration attached to any Behavior Tree node, specifying its cap,
/// reset scope, and mandatory exhausted target.
/// </summary>
public sealed record BehaviorCountSpec
{
    /// <summary>Gets the maximum number of spends allowed before <see cref="Exhausted"/> triggers.</summary>
    public required int Cap { get; init; }

    /// <summary>Gets the lifetime scope of this counter.</summary>
    public CountScope Scope { get; init; } = CountScope.Node;

    /// <summary>Gets the target or directive executed when this counter is exhausted.</summary>
    public NextTarget Exhausted { get; init; } = FlowDirective.Escalate;

    /// <summary>Gets an optional human-readable reason recorded when exhausted.</summary>
    public string? ExhaustedReason { get; init; }
}
