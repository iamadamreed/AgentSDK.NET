namespace AgentSdk.Abstractions.Harness;

/// <summary>
/// Callback invoked by harness drivers whenever a CLI requests runtime tool permission.
/// </summary>
public interface IRuntimePermissionCallback
{
    /// <summary>
    /// Evaluates whether the requested tool call may execute.
    /// </summary>
    /// <param name="request">The normalized permission request.</param>
    /// <param name="ct">Cancellation token.</param>
    ValueTask<ToolPermissionDecision> EvaluateAsync(
        ToolPermissionRequest request,
        CancellationToken ct = default);
}
