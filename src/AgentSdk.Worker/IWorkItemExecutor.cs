using AgentSdk.WorkQueue;

namespace AgentSdk.Worker;

/// <summary>
/// Executes a leased distributed work item pulled from the JetStream work queue.
/// </summary>
public interface IWorkItemExecutor
{
    /// <summary>
    /// Runs the leased work item and returns its terminal <see cref="WorkResult"/> for acknowledgement and memoization.
    /// </summary>
    /// <param name="lease">The active work-queue lease granted to this worker.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The terminal execution result.</returns>
    Task<WorkResult> ExecuteAsync(WorkLease lease, CancellationToken ct = default);
}
