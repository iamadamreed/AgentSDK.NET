using AgentSdk.Abstractions.Artifacts;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Nats.Client;
using AgentSdk.Nats.Fabric;
using AgentSdk.Nats.Queue;
using AgentSdk.Nats.Registries;
using AgentSdk.Nats.Serialization;
using AgentSdk.Nats.Storage;
using AgentSdk.Session.Storage;
using AgentSdk.WorkQueue;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NATS.Client.Core;

namespace AgentSdk.Nats.DependencyInjection;

/// <summary>
/// Dependency-injection registration helpers for the optional <c>AgentSdk.Nats</c> distributed fabric.
/// </summary>
public static class NatsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the NATS JetStream, KV, Object Store, work queue, registries, and optional distributed <see cref="IAgentClient"/> services.
    /// </summary>
    /// <param name="services">The target service collection.</param>
    /// <param name="configure">Optional callback to configure <see cref="NatsFabricOptions"/>.</param>
    /// <returns>The updated service collection.</returns>
    public static IServiceCollection AddAgentNats(
        this IServiceCollection services,
        Action<NatsFabricOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        NatsFabricOptions options = new();
        configure?.Invoke(options);

        services.AddSingleton(options);
        services.AddSingleton<SubjectRegistry>(sp => new SubjectRegistry(sp.GetRequiredService<NatsFabricOptions>()));
        services.TryAddSingleton<IAgentSerializer>(_ => NatsSerializerFactory.CreateDefault());
        // Register an explicit AOT-safe source-generated serializer registry instead of the reflection-default AddNatsClient.
        services.TryAddSingleton<INatsSerializerRegistry>(_ =>
            new NatsJsonContextSerializerRegistry(NatsJsonContext.Default, AgentSdkJsonContext.Default));
        services.TryAddSingleton<INatsConnection>(sp => CreateConnection(
            sp.GetRequiredService<NatsFabricOptions>(),
            sp.GetRequiredService<INatsSerializerRegistry>()));
        services.AddSingleton<NatsFabricProvisioner>();

        services.AddSingleton<NatsSessionJournal>();
        services.Replace(ServiceDescriptor.Singleton<ISessionJournal>(sp => sp.GetRequiredService<NatsSessionJournal>()));

        services.AddSingleton<NatsSessionRegistry>();
        services.Replace(ServiceDescriptor.Singleton<ISessionRegistry>(sp => sp.GetRequiredService<NatsSessionRegistry>()));

        services.AddSingleton<NatsArtifactStore>();
        services.Replace(ServiceDescriptor.Singleton<IArtifactStore>(sp => sp.GetRequiredService<NatsArtifactStore>()));

        services.AddSingleton<NatsWorkerRegistry>();

        services.AddSingleton<NatsCapabilityRegistry>();
        services.Replace(ServiceDescriptor.Singleton<ICapabilityRegistry>(sp => sp.GetRequiredService<NatsCapabilityRegistry>()));

        services.AddSingleton<NatsWorkQueue>(sp => new NatsWorkQueue(
            sp.GetRequiredService<INatsConnection>(),
            sp.GetRequiredService<NatsFabricProvisioner>(),
            sp.GetRequiredService<SubjectRegistry>(),
            sp.GetRequiredService<NatsWorkerRegistry>(),
            sp.GetRequiredService<IAgentSerializer>(),
            sp.GetService<TimeProvider>(),
            onDeadLetter: null,
            sp.GetRequiredService<NatsFabricOptions>()));
        services.Replace(ServiceDescriptor.Singleton<IWorkQueue>(sp => sp.GetRequiredService<NatsWorkQueue>()));

        if (options.UseNatsAgentClient)
        {
            services.AddSingleton<NatsAgentClient>(sp => new NatsAgentClient(
                sp.GetRequiredService<INatsConnection>(),
                sp.GetRequiredService<SubjectRegistry>(),
                sp.GetRequiredService<NatsSessionJournal>(),
                sp.GetRequiredService<NatsSessionRegistry>(),
                sp.GetRequiredService<NatsWorkerRegistry>(),
                sp.GetRequiredService<IAgentSerializer>(),
                sp.GetService<TimeProvider>()));
            services.Replace(ServiceDescriptor.Singleton<IAgentClient>(sp => sp.GetRequiredService<NatsAgentClient>()));
        }

        return services;
    }

    private static NatsConnection CreateConnection(
        NatsFabricOptions options,
        INatsSerializerRegistry serializerRegistry)
    {
        NatsOpts opts = NatsOpts.Default with
        {
            Url = options.Url,
            SerializerRegistry = serializerRegistry,
        };
        if (options.ConfigureConnection is not null)
        {
            opts = options.ConfigureConnection(opts);
        }

        return new NatsConnection(opts);
    }
}
