namespace AgentSdk.Statechart;

/// <summary>
/// Describes a single safety or liveness violation discovered by static path checking.
/// </summary>
/// <param name="Code">A machine-readable violation code (for example, <c>DeadEnd</c> or <c>UnboundedCycle</c>).</param>
/// <param name="StateId">The state identifier where the violation occurred.</param>
/// <param name="Message">A human-readable description of the violation.</param>
/// <param name="Path">Optional sequence of event names leading to the violating state.</param>
public sealed record PathCheckViolation(
    string Code,
    string StateId,
    string Message,
    IReadOnlyList<string>? Path = null);
