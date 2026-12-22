using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class PluginPoolHostedServices
{
    internal static IServiceCollection AddPooledInstances(this IServiceCollection services)
    {
        services.AddSingleton<PooledBindings>();
        services.AddSingleton(sp => new HostEndpoints(
            sp.GetRequiredService<PooledBindings>(),
            sp.GetRequiredService<IPooledInstanceHosts>(),
            replicaId => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Envelope.PoolHostObservers>().PoolOf(replicaId),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HostEndpoints>>()));
        services.AddSingleton<GenerationInstanceFacts>();
        services.AddSingleton<IPooledInstanceFacts>(sp => sp.GetRequiredService<GenerationInstanceFacts>());
        services.AddSingleton<Reeve.Infrastructure.Cluster.Generations.IGenerationView>(sp => sp.GetRequiredService<GenerationInstanceFacts>());
        services.AddSingleton<IPooledInstanceAssembly>(sp => new ManagerInstanceAssembly(
            () => sp.GetRequiredService<PluginInstanceManager>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ManagerInstanceAssembly>>()));
        services.AddSingleton<PooledInstanceHosts>();
        services.AddSingleton<IPooledInstanceHosts>(sp => sp.GetRequiredService<PooledInstanceHosts>());
        services.AddSingleton<IOpenScopePaths>(sp => sp.GetRequiredService<GrainTypeScopes>());
        services.AddSingleton<ITypeScopes>(sp => sp.GetRequiredService<GrainTypeScopes>());
        services.AddSingleton(sp => new GrainTypeScopes(
            sp.GetRequiredService<PluginAssemblyHashes>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Files.IPluginFileLists>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolAssignments>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Envelope.GrainPoolCallers>(),
            sp.GetRequiredService<PooledBindings>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Egress.PoolEgressAccess>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PluginsOptions>>(),
            sp.GetRequiredService<IPooledTypeJudge>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PoolFailures>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>().ReplicaId,
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.ReplicaProcessIdentity>().Local.ProcessId.ToString("N"),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<GrainTypeScopes>>()));
        return services;
    }

    internal static IServiceCollection AddPluginPoolHostedServices(this IServiceCollection services)
    {
        services.AddHostedService<PluginHostedService>();
        return services;
    }
}
