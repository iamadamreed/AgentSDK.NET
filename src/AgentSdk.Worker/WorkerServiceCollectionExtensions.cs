using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Security;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Holder;
using AgentSdk.Hosting.Processes.Sandbox;
using AgentSdk.Mcp;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Queue;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;

namespace AgentSdk.Worker;

/// <summary>
/// Dependency-injection registration helpers for the optional <c>AgentSdk.Worker</c> host daemon.
/// </summary>
public static class WorkerServiceCollectionExtensions
{
    private static readonly object InnerProcessHostKey = new();

    /// <summary>
    /// Registers <see cref="AgentWorkerOptions"/>, <see cref="OnDemandBundleArchiveCache"/>,
    /// <see cref="AgentWorkerService"/> (as singleton and <see cref="IHostedService"/>), and
    /// optional holder/sandbox <see cref="IProcessHost"/> decoration.
    /// </summary>
    /// <param name="services">The target service collection.</param>
    /// <param name="configure">Optional callback to configure <see cref="AgentWorkerOptions"/>.</param>
    /// <returns>The updated service collection.</returns>
    public static IServiceCollection AddAgentWorker(
        this IServiceCollection services,
        Action<AgentWorkerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        AgentWorkerOptions options = new();
        configure?.Invoke(options);

        services.Replace(ServiceDescriptor.Singleton(options));
        RegisterDecoratedProcessHostIfConfigured(services, options);

        services.TryAddSingleton<OnDemandBundleArchiveCache>(static sp =>
        {
            AgentWorkerOptions workerOptions = sp.GetRequiredService<AgentWorkerOptions>();
            string cacheRoot = ResolveBundleCacheRoot(workerOptions);
            return new OnDemandBundleArchiveCache(
                sp.GetRequiredService<NatsArtifactStore>(),
                cacheRoot,
                sp.GetService<NatsCapabilityRegistry>());
        });

        services.TryAddSingleton(CreateWorkerMcpServer);

        services.TryAddSingleton<AgentWorkerService>(static sp => new AgentWorkerService(
            sp.GetRequiredService<AgentWorkerOptions>(),
            sp.GetRequiredService<INatsConnection>(),
            sp.GetRequiredService<NatsFabricProvisioner>(),
            sp.GetRequiredService<SubjectRegistry>(),
            sp.GetRequiredService<NatsSessionJournal>(),
            sp.GetRequiredService<NatsSessionRegistry>(),
            sp.GetRequiredService<NatsWorkerRegistry>(),
            sp.GetRequiredService<NatsCapabilityRegistry>(),
            sp.GetRequiredService<NatsArtifactStore>(),
            sp.GetRequiredService<NatsWorkQueue>(),
            sp.GetRequiredService<IAgentSerializer>(),
            sp.GetServices<IHarnessDriver>(),
            sp.GetService<WorkerToolchainProbe>(),
            sp.GetService<IWorkItemExecutor>(),
            sp.GetService<IProcessHost>(),
            sp.GetService<WorkerMcpServer>(),
            sp.GetService<ICrashLoopBreaker>(),
            sp.GetService<IHostAdmissionController>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<ILogger<AgentWorkerService>>(),
            sp.GetService<IAccountCredentialStore>(),
            sp.GetService<IAccountPool>(),
            sp.GetServices<ISessionMcpServerProvider>()));

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, AgentWorkerService>(
                static sp => sp.GetRequiredService<AgentWorkerService>()));
        return services;
    }

    private static WorkerMcpServer CreateWorkerMcpServer(IServiceProvider sp) =>
        new(
            artifactStore: sp.GetService<IArtifactStore>(),
            collaborationHandler: sp.GetService<ICollaborationBusHandler>(),
            subagentHandler: sp.GetService<ISubagentBusHandler>(),
            humanGateHandler: sp.GetService<IHumanGateBusHandler>(),
            behaviorHandler: sp.GetService<IBehaviorDecisionHandler>(),
            credentialResolver: sp.GetService<ICredentialResolver>(),
            timeProvider: sp.GetService<TimeProvider>());

    internal static string ResolveWorkerTempPath(AgentWorkerOptions options, string subdirectory) =>
        Path.Combine(
            Path.GetTempPath(),
            "agentsdk-workers",
            SubjectRegistry.SanitizeToken(options.WorkerId.Value),
            subdirectory);

    private static void RegisterDecoratedProcessHostIfConfigured(
        IServiceCollection services,
        AgentWorkerOptions options)
    {
        if (!options.EnableHolderSupervision && options.SandboxPolicy is null)
        {
            return;
        }

        if (!options.EnableHolderSupervision)
        {
            ServiceDescriptor? existingDescriptor = services.LastOrDefault(
                static descriptor => descriptor.ServiceType == typeof(IProcessHost)
                    && !descriptor.IsKeyedService);
            bool alreadyKeyed = services.Any(static d =>
                d.ServiceType == typeof(IProcessHost) && ReferenceEquals(d.ServiceKey, InnerProcessHostKey));
            if (existingDescriptor is not null && !alreadyKeyed)
            {
                ServiceDescriptor keyedInner = CreateKeyedDescriptor(existingDescriptor);
                services.Replace(keyedInner);
            }
        }

        bool hasKeyedInner = services.Any(static d =>
            d.ServiceType == typeof(IProcessHost) && ReferenceEquals(d.ServiceKey, InnerProcessHostKey));

        services.Replace(ServiceDescriptor.Singleton<IProcessHost>(sp =>
        {
            AgentWorkerOptions workerOptions = sp.GetRequiredService<AgentWorkerOptions>();
            TimeProvider? timeProvider = sp.GetService<TimeProvider>();

            IProcessHost innerHost = CreateInnerProcessHost(sp, workerOptions, hasKeyedInner, timeProvider);
            return workerOptions.SandboxPolicy is null
                ? innerHost
                : new SandboxedProcessHost(innerHost, workerOptions.SandboxPolicy, timeProvider);
        }));
    }

    private static ServiceDescriptor CreateKeyedDescriptor(ServiceDescriptor existing)
    {
        if (existing.ImplementationInstance is { } instance)
        {
            return ServiceDescriptor.KeyedSingleton(typeof(IProcessHost), InnerProcessHostKey, instance);
        }

        if (existing.ImplementationFactory is { } factory)
        {
            return ServiceDescriptor.KeyedSingleton(
                typeof(IProcessHost),
                InnerProcessHostKey,
                (sp, _) => factory(sp));
        }

        if (existing.ImplementationType is { } implementationType)
        {
            return new ServiceDescriptor(
                typeof(IProcessHost),
                InnerProcessHostKey,
                implementationType,
                existing.Lifetime);
        }

        throw new InvalidOperationException("Unsupported IProcessHost ServiceDescriptor registration.");
    }

    private static IProcessHost CreateInnerProcessHost(
        IServiceProvider sp,
        AgentWorkerOptions workerOptions,
        bool hasKeyedInner,
        TimeProvider? timeProvider)
    {
        if (workerOptions.EnableHolderSupervision)
        {
            string holderRoot = ResolveWorkerTempPath(workerOptions, "holders");

            string? holderExecutablePath = workerOptions.HolderExecutablePath;
            if (string.IsNullOrWhiteSpace(holderExecutablePath) && workerOptions.RequireOutOfProcessHolder)
            {
                holderExecutablePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(holderExecutablePath))
                {
                    throw new InvalidOperationException(
                        "RequireOutOfProcessHolder is enabled, but neither AgentWorkerOptions.HolderExecutablePath nor Environment.ProcessPath is available.");
                }
            }

            return new HolderProcessHost(
                new ProcessSupervisionOptions
                {
                    StateRootDirectory = holderRoot,
                    HolderExecutablePath = holderExecutablePath,
                },
                timeProvider,
                sp.GetService<ILogger<HolderProcessHost>>());
        }

        if (hasKeyedInner)
        {
            return sp.GetRequiredKeyedService<IProcessHost>(InnerProcessHostKey);
        }

        return new LocalProcessHost(timeProvider, sp.GetService<ILogger<LocalProcessHost>>());
    }

    private static string ResolveBundleCacheRoot(AgentWorkerOptions options) =>
        string.IsNullOrWhiteSpace(options.BundleCacheRootDirectory)
            ? ResolveWorkerTempPath(options, "bundles")
            : Path.GetFullPath(options.BundleCacheRootDirectory);
}
