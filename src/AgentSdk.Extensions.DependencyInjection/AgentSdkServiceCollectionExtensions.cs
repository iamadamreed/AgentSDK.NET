using System.Diagnostics.CodeAnalysis;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Security;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Materialization;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Mcp;
using AgentSdk.Session;
using AgentSdk.Session.Storage;
using AgentSdk.Statechart;
using AgentSdk.WorkQueue;
using AgentSdk.WorkQueue.Governance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentSdk.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for registering core AgentSDK.NET services with an <see cref="IServiceCollection"/>.
/// </summary>
public static class AgentSdkServiceCollectionExtensions
{
    /// <summary>
    /// Registers core AgentSDK.NET singletons using in-memory defaults and local process execution.
    /// </summary>
    /// <remarks>
    /// This package intentionally does not reference concrete harness driver assemblies.
    /// Host applications should register concrete drivers (for example <c>ClaudeHarnessDriver</c>,
    /// <c>AntigravityHarnessDriver</c>, or <c>GrokHarnessDriver</c>) via
    /// <see cref="AddHarnessDriver{TDriver}"/> or <see cref="AddHarnessDriver(IServiceCollection, Func{IServiceProvider, IHarnessDriver})"/>.
    /// Calling this method multiple times keeps the first registered <see cref="AgentSdkOptions"/> instance.
    /// </remarks>
    /// <param name="services">The target service collection.</param>
    /// <param name="configure">Optional callback to configure <see cref="AgentSdkOptions"/>.</param>
    /// <returns>The updated <paramref name="services"/> instance.</returns>
    public static IServiceCollection AddAgentSdk(
        this IServiceCollection services,
        Action<AgentSdkOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        AgentSdkOptions options = new();
        configure?.Invoke(options);

        services.TryAddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);

        RegisterHostingAndCapabilities(services, options);
        RegisterSessionAndOrchestration(services);

        return services;
    }

    private static void RegisterHostingAndCapabilities(IServiceCollection services, AgentSdkOptions options)
    {
        if (options.RegisterLocalProcessHost)
        {
            services.TryAddSingleton<IProcessHost>(static sp =>
                new LocalProcessHost(
                    sp.GetService<TimeProvider>(),
                    sp.GetService<ILogger<LocalProcessHost>>()));
        }

        services.TryAddSingleton<ICapabilityRegistry>(static sp =>
        {
            InMemoryCapabilityRegistry registry = new();
            AgentSdkOptions resolvedOptions = sp.GetRequiredService<AgentSdkOptions>();
            resolvedOptions.ConfigureCapabilities?.Invoke(registry);
            return registry;
        });

        services.TryAddSingleton<IToolPolicyCompiler, ToolPolicyCompiler>();
        services.TryAddSingleton<IBundleMaterializer>(static sp =>
            new BundleMaterializer(sp.GetRequiredService<IToolPolicyCompiler>()));

        services.TryAddSingleton<ICommandProbeRunner>(static sp =>
            new ProcessHostCommandProbeRunner(sp.GetRequiredService<IProcessHost>()));
        services.TryAddSingleton(static sp =>
            new WorkerToolchainProbe(sp.GetRequiredService<ICommandProbeRunner>()));
    }

    private static void RegisterSessionAndOrchestration(IServiceCollection services)
    {
        services.TryAddSingleton<InMemorySessionStore>();
        services.TryAddSingleton<ISessionJournal>(static sp => sp.GetRequiredService<InMemorySessionStore>());
        services.TryAddSingleton<ISessionRegistry>(static sp => sp.GetRequiredService<InMemorySessionStore>());
        services.TryAddSingleton<IArtifactStore>(static sp =>
            new InMemoryArtifactStore(sp.GetRequiredService<TimeProvider>()));

        services.TryAddSingleton(static sp => new WorkerMcpServer(
            artifactStore: sp.GetService<IArtifactStore>(),
            collaborationHandler: sp.GetService<ICollaborationBusHandler>(),
            subagentHandler: sp.GetService<ISubagentBusHandler>(),
            humanGateHandler: sp.GetService<IHumanGateBusHandler>(),
            statechartHandler: sp.GetService<IStatechartDecisionHandler>(),
            credentialResolver: sp.GetService<ICredentialResolver>(),
            timeProvider: sp.GetService<TimeProvider>()));

        services.TryAddSingleton<IAgentClient>(CreateDirectAgentClient);
        services.TryAddSingleton<IStatechartEngine>(static _ => new StatechartEngine());
        services.TryAddSingleton<IAgentGovernor>(static sp =>
            new AgentGovernor(sp.GetRequiredService<AgentSdkOptions>().DefaultGovernorPolicy));
        services.TryAddSingleton<IRunTreeCoordinator, RunTreeCoordinator>();
        services.TryAddSingleton<IWorkQueue>(static sp =>
            new InMemoryWorkQueue(sp.GetRequiredService<TimeProvider>()));
    }

    private static DirectAgentClient CreateDirectAgentClient(IServiceProvider sp)
    {
        AgentSdkOptions resolvedOptions = sp.GetRequiredService<AgentSdkOptions>();
        DirectAgentClientOptions clientOptions = new()
        {
            CapabilityRegistry = sp.GetRequiredService<ICapabilityRegistry>(),
            ToolPolicyCompiler = sp.GetRequiredService<IToolPolicyCompiler>(),
            BundleMaterializer = sp.GetRequiredService<IBundleMaterializer>(),
            McpServer = sp.GetService<WorkerMcpServer>(),
            ProcessHost = sp.GetRequiredService<IProcessHost>(),
            Journal = sp.GetRequiredService<ISessionJournal>(),
            Registry = sp.GetRequiredService<ISessionRegistry>(),
            ArtifactStore = sp.GetRequiredService<IArtifactStore>(),
            TimeProvider = sp.GetRequiredService<TimeProvider>(),
            Drivers = [.. sp.GetServices<IHarnessDriver>()],
            SessionStateRootDirectory = resolvedOptions.SessionStateRootDirectory,
            DefaultIdleSleepTimeout = resolvedOptions.IdleSleepTimeout,
        };

        resolvedOptions.ConfigureClient?.Invoke(clientOptions);
        return new DirectAgentClient(clientOptions);
    }

    /// <summary>
    /// Registers a concrete <see cref="IHarnessDriver"/> implementation as a singleton.
    /// </summary>
    /// <typeparam name="TDriver">The concrete harness driver type supplied by the host application.</typeparam>
    /// <param name="services">The target service collection.</param>
    /// <returns>The updated <paramref name="services"/> instance.</returns>
    public static IServiceCollection AddHarnessDriver<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TDriver>(
        this IServiceCollection services)
        where TDriver : class, IHarnessDriver
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IHarnessDriver, TDriver>();
        return services;
    }

    /// <summary>
    /// Registers a concrete <see cref="IHarnessDriver"/> singleton constructed by <paramref name="factory"/>.
    /// </summary>
    /// <param name="services">The target service collection.</param>
    /// <param name="factory">Factory delegate creating the harness driver instance.</param>
    /// <returns>The updated <paramref name="services"/> instance.</returns>
    public static IServiceCollection AddHarnessDriver(
        this IServiceCollection services,
        Func<IServiceProvider, IHarnessDriver> factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        services.AddSingleton(factory);
        return services;
    }
}
