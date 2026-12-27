namespace AgentSdk.BehaviorTree;

/// <summary>
/// Execution limits enforced by the Behavior Tree engine sandbox.
/// </summary>
public sealed record BehaviorLimits
{
    /// <summary>Gets the default maximum metered evaluation steps allowed per tick.</summary>
    public const int DefaultMaxStepsPerTick = 10_000;

    /// <summary>Gets the maximum metered evaluation steps permitted in a single tick.</summary>
    public int MaxStepsPerTick { get; init; } = DefaultMaxStepsPerTick;
}
