using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Hosting;

/// <summary>
/// Exports and restores isolated Git workspaces across distributed hosts without direct host-to-host file mounts.
/// </summary>
public interface IWorkspaceSynchronizer
{
    /// <summary>
    /// Exports committed history, dirty tracked changes, and safe untracked files from <paramref name="workingDirectory"/>.
    /// </summary>
    /// <param name="runId">Owning run identifier.</param>
    /// <param name="workingDirectory">Source workspace directory.</param>
    /// <param name="baseCommitSha">Optional base commit SHA for incremental bundling.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The manifest describing the uploaded workspace objects.</returns>
    Task<WorkspaceBundleManifest> ExportAsync(
        RunId runId,
        string workingDirectory,
        string? baseCommitSha = null,
        CancellationToken ct = default);

    /// <summary>
    /// Restores a previously exported workspace bundle into <paramref name="targetWorkingDirectory"/>.
    /// </summary>
    /// <param name="manifest">Manifest identifying the objects to restore.</param>
    /// <param name="targetWorkingDirectory">Target isolated workspace directory.</param>
    /// <param name="ct">Cancellation token.</param>
    Task ImportAsync(
        WorkspaceBundleManifest manifest,
        string targetWorkingDirectory,
        CancellationToken ct = default);
}
