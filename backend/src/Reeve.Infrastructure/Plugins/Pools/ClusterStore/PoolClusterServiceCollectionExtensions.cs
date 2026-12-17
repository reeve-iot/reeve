using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public static class PoolClusterServiceCollectionExtensions
{
    public static IServiceCollection AddPoolClusterStore(this IServiceCollection services)
    {
        services.AddSingleton<PoolClusterStores>();
        services.AddSingleton<PoolGrainStates>();
        services.AddSingleton<PoolCaStore>();
        services.AddSingleton<IPoolCertificateAuthority, PoolCertificateAuthority>();
        return services;
    }
}
