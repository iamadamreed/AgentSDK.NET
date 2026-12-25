using Microsoft.Extensions.DependencyInjection;

namespace AgentSdk.AotSmoke;

internal sealed class AotServiceCollection : List<ServiceDescriptor>, IServiceCollection;
