namespace AgentSdk.WorkQueue.Payloads;

/// <summary>
/// Typed work-item payload for forking a warm-cache child subagent session.
/// </summary>
/// <param name="BranchName">Logical branch name assigned to the forked subagent.</param>
/// <param name="ChildSessionId">Session identifier assigned to the forked child.</param>
/// <param name="ParentSessionId">Session identifier of the parent being forked.</param>
/// <param name="TaskPrompt">Task prompt executed by the forked subagent.</param>
/// <param name="ArtifactRefs">Optional artifact references passed to the forked child.</param>
/// <param name="GroupId">Optional parallel barrier group identifier.</param>
public sealed record SubagentForkWorkPayload(
    string BranchName,
    string ChildSessionId,
    string ParentSessionId,
    string TaskPrompt,
    IReadOnlyList<string>? ArtifactRefs = null,
    string? GroupId = null);
