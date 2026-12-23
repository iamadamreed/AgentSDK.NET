using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Launch request passed to an <see cref="IProcessHost"/> implementation.
/// </summary>
/// <param name="SessionId">The owning session identifier.</param>
/// <param name="AgentEpoch">The monotonic agent process epoch for this session.</param>
/// <param name="Plan">The isolated launch plan.</param>
public sealed record ProcessLaunchRequest(
    SessionId SessionId,
    ulong AgentEpoch,
    AgentLaunchPlan Plan);
