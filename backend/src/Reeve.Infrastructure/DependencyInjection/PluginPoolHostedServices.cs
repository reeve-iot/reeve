using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class PluginPoolHostedServices
{
    internal static IServiceCollection AddPooledInstances(this IServiceCollection services)
    {
        services.AddSingleton<PooledBindings>();
        services.AddSingleton<HostEndpoints>();
        services.AddSingleton<PooledScopes>();
        services.AddSingleton<IPooledScopes>(sp => sp.GetRequiredService<PooledScopes>());
        services.AddSingleton<IOpenScopePaths>(sp => sp.GetRequiredService<PooledScopes>());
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
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PoolCalls>().Failures,
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>().ReplicaId,
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.ReplicaProcessIdentity>().Local.ProcessId.ToString("N"),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<GrainTypeScopes>>()));
        return services;
    }

    internal static IServiceCollection AddPluginPoolHostedServices(this IServiceCollection services)
    {
        services.AddHostedService(sp => sp.GetRequiredService<ExternalPoolSessions>());
        services.AddHostedService<PluginHostedService>();
        services.AddHostedService<PoolSessionLossCleanup>();
        return services;
    }
}
