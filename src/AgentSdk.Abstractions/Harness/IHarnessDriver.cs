using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;

namespace AgentSdk.Abstractions.Harness;

/// <summary>
/// Lean provider driver that plans isolated CLI launches and opens protocol connections.
/// </summary>
public interface IHarnessDriver
{
    /// <summary>Gets the unique provider identifier handled by this driver.</summary>
    AgentProviderId ProviderId { get; }

    /// <summary>Gets static baseline capabilities declared prior to handshake negotiation.</summary>
    AgentCapabilities StaticCapabilities { get; }

    /// <summary>
    /// Builds a self-contained launch plan without spawning any process.
    /// </summary>
    /// <param name="spec">The session start specification.</param>
    AgentLaunchPlan PlanLaunch(HarnessStartSpec spec);

    /// <summary>
    /// Opens a wire protocol connection over the supplied <paramref name="stdin"/> writer.
    /// </summary>
    /// <param name="spec">The session start specification.</param>
    /// <param name="stdin">Writer connected to the process standard input stream.</param>
    /// <param name="permissionCallback">Runtime permission callback for tool approval requests.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IHarnessConnection> OpenConnectionAsync(
        HarnessStartSpec spec,
        ILineWriter stdin,
        IRuntimePermissionCallback permissionCallback,
        CancellationToken ct = default);

    /// <summary>
    /// Copies minimal provider-specific session transcript or database artifacts from a parent session's
    /// isolated <paramref name="sourceConfigDirectory"/> into a forked child's <paramref name="targetConfigDirectory"/>.
    /// </summary>
    /// <param name="sourceConfigDirectory">Source session config directory.</param>
    /// <param name="targetConfigDirectory">Target forked session config directory.</param>
    /// <param name="vendorSessionId">Provider-native parent session identifier.</param>
    void StageForkSessionFiles(
        string sourceConfigDirectory,
        string targetConfigDirectory,
        string vendorSessionId)
    {
    }

    /// <summary>
    /// Reads refreshed auth-file bytes written by the harness CLI during a session run,
    /// returning <see langword="null"/> when no change occurred or the driver does not persist refreshed auth files.
    /// </summary>
    /// <param name="configDirectory">The isolated session config directory used at launch.</param>
    /// <param name="launchedAuth">The authentication material staged when the process launched.</param>
    byte[]? TryReadRefreshedAuthFile(
        string configDirectory,
        AccountAuthMaterial launchedAuth) => null;
}
