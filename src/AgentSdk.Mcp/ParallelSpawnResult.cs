namespace AgentSdk.Mcp;

/// <summary>
/// Result returned after enqueueing a parallel fan-out of child subagents.
/// </summary>
/// <param name="GroupId">Identifier of the parallel task group.</param>
/// <param name="ChildIds">Identifiers of the enqueued child runs or sessions.</param>
public sealed record ParallelSpawnResult(
    string GroupId,
    IReadOnlyList<string> ChildIds);
