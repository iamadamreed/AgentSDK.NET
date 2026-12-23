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
}
