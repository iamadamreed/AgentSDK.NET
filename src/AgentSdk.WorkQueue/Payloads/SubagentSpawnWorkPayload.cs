namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// Typed work-item payload for spawning a child subagent session.
/// </summary>
/// <param name="Agent">Target agent package name or slug.</param>
/// <param name="Brief">Task brief delivered to the child subagent.</param>
/// <param name="ChildRunId">Run identifier assigned to the child subagent.</param>
/// <param name="ChildSessionId">Session identifier assigned to the child subagent.</param>
/// <param name="ParentSessionId">Session identifier of the spawning parent.</param>
/// <param name="ArtifactRefs">Optional artifact references passed to the child.</param>
/// <param name="Branch">Optional workspace or logical branch name.</param>
/// <param name="GroupId">Optional parallel barrier group identifier.</param>
public sealed record SubagentSpawnWorkPayload(
    string Agent,
    string Brief,
    string ChildRunId,
    string ChildSessionId,
    string ParentSessionId,
    IReadOnlyList<string>? ArtifactRefs = null,
    string? Branch = null,
    string? GroupId = null);
