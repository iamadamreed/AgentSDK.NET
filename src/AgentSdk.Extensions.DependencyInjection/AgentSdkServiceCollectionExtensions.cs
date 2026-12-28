using System.Diagnostics.CodeAnalysis;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Security;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Materialization;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Mcp;
using AgentSdk.Session;
using AgentSdk.Session.Storage;
using AgentSdk.BehaviorTree;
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
    /// <para>
    /// Every default registration uses <c>TryAddSingleton</c>, so pre-registered services (such as a custom
    /// <see cref="TimeProvider"/>, <see cref="IProcessHost"/>, <see cref="ISessionJournal"/>, or
    /// <see cref="IAgentClient"/>) take precedence, and calling this method multiple times keeps the first
    /// registered <see cref="AgentSdkOptions"/> instance.
    /// </para>
    /// <para>
    /// Singleton registrations include: <see cref="AgentSdkOptions"/>, <see cref="TimeProvider"/>
    /// (<see cref="TimeProvider.System"/>), <see cref="IProcessHost"/> (<see cref="LocalProcessHost"/>
    /// when <see cref="AgentSdkOptions.RegisterLocalProcessHost"/> is <see langword="true"/>),
    /// <see cref="ICapabilityRegistry"/> (<see cref="InMemoryCapabilityRegistry"/> configured via
    /// <see cref="AgentSdkOptions.ConfigureCapabilities"/>), <see cref="IToolPolicyCompiler"/>,
    /// <see cref="IBundleMaterializer"/>, <see cref="ICommandProbeRunner"/>,
    /// <see cref="WorkerToolchainProbe"/>, <see cref="InMemorySessionStore"/> (forwarded as both
    /// <see cref="ISessionJournal"/> and <see cref="ISessionRegistry"/>), <see cref="IArtifactStore"/>
    /// (<see cref="InMemoryArtifactStore"/>), <see cref="WorkerMcpServer"/>,
    /// <see cref="IAgentClient"/> (<see cref="DirectAgentClient"/> customized via
    /// <see cref="AgentSdkOptions.ConfigureClient"/>), <see cref="IBehaviorTreeEngine"/>,
    /// <see cref="IAgentGovernor"/> (using <see cref="AgentSdkOptions.DefaultGovernorPolicy"/>),
    /// <see cref="IRunTreeCoordinator"/>, and <see cref="IWorkQueue"/>
    /// (<see cref="InMemoryWorkQueue"/>).
    /// </para>
    /// <para>
    /// This package intentionally does not reference concrete harness driver assemblies. Host
    /// applications should register concrete drivers (for example <c>ClaudeHarnessDriver</c>,
    /// <c>AntigravityHarnessDriver</c>, or <c>GrokHarnessDriver</c>) via
    /// <see cref="AddHarnessDriver{TDriver}"/> or
    /// <see cref="AddHarnessDriver(IServiceCollection, Func{IServiceProvider, IHarnessDriver})"/>.
    /// <see cref="WorkerMcpServer"/> optionally resolves <see cref="ICollaborationBusHandler"/>,
    /// <see cref="ISubagentBusHandler"/>, <see cref="IHumanGateBusHandler"/>,
    /// <see cref="IBehaviorDecisionHandler"/>, and <see cref="ICredentialResolver"/> when registered.
    /// </para>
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

        int countBefore = services.Count;
        services.TryAddSingleton(options);
        bool optionsAdded = services.Count > countBefore;
        services.TryAddSingleton(TimeProvider.System);

        RegisterHostingAndCapabilities(services, options, optionsAdded);
        RegisterSessionAndOrchestration(services);

        return services;
    }

    private static void RegisterHostingAndCapabilities(
        IServiceCollection services,
        AgentSdkOptions options,
        bool optionsAdded)
    {
        if (optionsAdded && options.RegisterLocalProcessHost)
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
            behaviorHandler: sp.GetService<IBehaviorDecisionHandler>(),
            credentialResolver: sp.GetService<ICredentialResolver>(),
            timeProvider: sp.GetService<TimeProvider>()));

        services.TryAddSingleton<IAgentClient>(CreateDirectAgentClient);
        services.TryAddSingleton<IBehaviorTreeEngine>(static _ => new BehaviorTreeEngine());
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
            AccountCredentialStore = sp.GetService<IAccountCredentialStore>(),
            OAuthRefreshCoordinator = sp.GetService<IOAuthRefreshCoordinator>(),
            AccountPool = sp.GetService<IAccountPool>(),
            CrashLoopBreaker = sp.GetService<ICrashLoopBreaker>(),
            AdmissionController = sp.GetService<IHostAdmissionController>(),
            DefaultCustomMcpServers = [.. sp.GetServices<NamedCustomMcpServer>()],
            CustomMcpServerProviders = [.. sp.GetServices<ISessionMcpServerProvider>()],
        };

        resolvedOptions.ConfigureClient?.Invoke(clientOptions);
        return new DirectAgentClient(clientOptions);
    }

    /// <summary>
    /// Registers a concrete <see cref="IHarnessDriver"/> implementation as a singleton.
    /// </summary>
    /// <remarks>
    /// Uses <c>AddSingleton</c> rather than <c>TryAddSingleton</c> so multiple providers can be
    /// registered side-by-side and resolved as <see cref="IEnumerable{T}"/> by
    /// <see cref="DirectAgentClient"/>.
    /// </remarks>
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
    /// <remarks>
    /// Uses <c>AddSingleton</c> rather than <c>TryAddSingleton</c> so multiple providers can be
    /// registered side-by-side and resolved as <see cref="IEnumerable{T}"/> by
    /// <see cref="DirectAgentClient"/>.
    /// </remarks>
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

    /// <summary>
    /// Registers a concrete <see cref="ISessionMcpServerProvider"/> implementation as a singleton.
    /// </summary>
    /// <typeparam name="TProvider">The concrete MCP server provider type supplied by the host application.</typeparam>
    /// <param name="services">The target service collection.</param>
    /// <returns>The updated <paramref name="services"/> instance.</returns>
    public static IServiceCollection AddSessionMcpServerProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>(
        this IServiceCollection services)
        where TProvider : class, ISessionMcpServerProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<ISessionMcpServerProvider, TProvider>();
        return services;
    }

    /// <summary>
    /// Registers an <see cref="ISessionMcpServerProvider"/> singleton constructed by <paramref name="factory"/>.
    /// </summary>
    /// <param name="services">The target service collection.</param>
    /// <param name="factory">Factory delegate creating the MCP server provider instance.</param>
    /// <returns>The updated <paramref name="services"/> instance.</returns>
    public static IServiceCollection AddSessionMcpServerProvider(
        this IServiceCollection services,
        Func<IServiceProvider, ISessionMcpServerProvider> factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        services.AddSingleton(factory);
        return services;
    }
}
