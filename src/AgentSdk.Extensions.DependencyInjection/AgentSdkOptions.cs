using AgentSdk.Abstractions.Hosting;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Session;
using AgentSdk.WorkQueue.Governance;

namespace AgentSdk.Extensions.DependencyInjection;

/// <summary>
/// Configuration options for registering AgentSDK.NET services with
/// <see cref="AgentSdkServiceCollectionExtensions.AddAgentSdk"/>.
/// </summary>
/// <remarks>
/// <see cref="AgentSdkServiceCollectionExtensions.AddAgentSdk"/> registers this options instance as a
/// singleton using <c>TryAddSingleton</c>, so the first registration wins if called more than once.
/// </remarks>
public sealed class AgentSdkOptions
{
    /// <summary>
    /// Gets or sets the optional default idle sleep timeout applied to sessions created by
    /// <see cref="DirectAgentClient"/>.
    /// </summary>
    /// <remarks>
    /// Passed to <see cref="DirectAgentClientOptions.DefaultIdleSleepTimeout"/> before
    /// <see cref="ConfigureClient"/> is invoked.
    /// </remarks>
    public TimeSpan? IdleSleepTimeout { get; set; }

    /// <summary>
    /// Gets or sets the optional default <see cref="GovernorPolicy"/> supplied to the registered
    /// <see cref="IAgentGovernor"/>.
    /// </summary>
    public GovernorPolicy? DefaultGovernorPolicy { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="LocalProcessHost"/> should be registered
    /// as the default <see cref="IProcessHost"/>. Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// Set this to <see langword="false"/> when supplying a custom or test <see cref="IProcessHost"/>
    /// singleton separately.
    /// </remarks>
    public bool RegisterLocalProcessHost { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional root directory for per-session state created by
    /// <see cref="DirectAgentClient"/>.
    /// </summary>
    /// <remarks>
    /// Passed to <see cref="DirectAgentClientOptions.SessionStateRootDirectory"/> before
    /// <see cref="ConfigureClient"/> is invoked.
    /// </remarks>
    public string? SessionStateRootDirectory { get; set; }

    /// <summary>
    /// Gets or sets an optional callback invoked when the default
    /// <see cref="ICapabilityRegistry"/> singleton is created.
    /// </summary>
    public Action<ICapabilityRegistry>? ConfigureCapabilities { get; set; }

    /// <summary>
    /// Gets or sets an optional callback invoked to customize
    /// <see cref="DirectAgentClientOptions"/> before constructing <see cref="DirectAgentClient"/>.
    /// </summary>
    /// <remarks>
    /// Runs after the DI container populates default dependencies and options properties, allowing
    /// callers to override any <see cref="DirectAgentClientOptions"/> field.
    /// </remarks>
    public Action<DirectAgentClientOptions>? ConfigureClient { get; set; }
}
