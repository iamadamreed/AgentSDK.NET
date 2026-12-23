using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Mcp;

/// <summary>
/// Handles fabric subagent tools (<c>spawn_subagent</c>, <c>fork_subagent</c>, <c>spawn_parallel</c>, <c>await_subagents</c>).
/// </summary>
public interface ISubagentBusHandler
{
    /// <summary>
    /// Creates a fresh child subagent run.
    /// </summary>
    /// <param name="parentSessionId">Calling parent session identifier.</param>
    /// <param name="request">Subagent spawn request details.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The spawned child run and session identifiers.</returns>
    Task<SpawnSubagentResult> SpawnSubagentAsync(
        SessionId parentSessionId,
        SpawnSubagentRequest request,
        CancellationToken ct = default);

    /// <summary>
    /// Forks the parent session natively on a new branch.
    /// </summary>
    /// <param name="parentSessionId">Calling parent session identifier.</param>
    /// <param name="branchName">Branch name for the forked session.</param>
    /// <param name="taskPrompt">Initial prompt for the forked child session.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The forked child session identifier.</returns>
    Task<ForkSubagentResult> ForkSubagentAsync(
        SessionId parentSessionId,
        string branchName,
        string taskPrompt,
        CancellationToken ct = default);

    /// <summary>
    /// Enqueues multiple child subagents concurrently with a join policy.
    /// </summary>
    /// <param name="parentSessionId">Calling parent session identifier.</param>
    /// <param name="tasks">Parallel child task specifications.</param>
    /// <param name="joinPolicy">Join policy (<c>"all"</c> or <c>"quorum"</c>).</param>
    /// <param name="quorum">Optional quorum threshold when <paramref name="joinPolicy"/> is <c>"quorum"</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The parallel group identifier and child identifiers.</returns>
    Task<ParallelSpawnResult> SpawnParallelAsync(
        SessionId parentSessionId,
        IReadOnlyList<ParallelTaskSpec> tasks,
        string joinPolicy,
        int? quorum,
        CancellationToken ct = default);

    /// <summary>
    /// Records a durable wait for <paramref name="childIds"/> so the parent can yield cleanly.
    /// </summary>
    /// <param name="parentSessionId">Calling parent session identifier.</param>
    /// <param name="childIds">Child run or session identifiers to await.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Yield directive or status message describing the pending wait.</returns>
    Task<string> AwaitSubagentsAsync(
        SessionId parentSessionId,
        IReadOnlyList<string> childIds,
        CancellationToken ct = default);
}
