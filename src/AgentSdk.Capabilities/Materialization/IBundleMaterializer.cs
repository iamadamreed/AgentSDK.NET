namespace AgentSdk.Capabilities.Materialization;

/// <summary>
/// Compiles and stages canonical agents, skills, MCP servers, and tool policies into
/// an isolated per-session directory tailored for a specific harness provider.
/// </summary>
public interface IBundleMaterializer
{
    /// <summary>
    /// Materializes a deterministic capability bundle strictly inside
    /// <see cref="BundleMaterializationRequest.ConfigDirectory"/>.
    /// </summary>
    /// <param name="request">The materialization request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The staged bundle descriptor, resolved MCP configs, and compiled tool policy.</returns>
    Task<BundleMaterializationResult> MaterializeAsync(
        BundleMaterializationRequest request,
        CancellationToken ct = default);
}
