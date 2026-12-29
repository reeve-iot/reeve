using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Supervision;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public static class PoolClusterServiceCollectionExtensions
{
    public static IServiceCollection AddPoolClusterStore(this IServiceCollection services)
    {
        services.AddSingleton<PoolClusterStores>();
        services.AddSingleton<PoolGrainStates>();
        services.AddSingleton<PoolCaStore>();
        services.AddSingleton<IPoolCertificateAuthority, PoolCertificateAuthority>();
        services.AddSingleton<IPoolMembership, StoredPoolMembership>();
        services.AddSingleton<PoolMembershipCopies>();
        services.AddSingleton(PoolClientSettings.Default);
        services.AddSingleton<IPoolMembershipWatch>(sp => new PoolSiloLossWatch(sp.GetRequiredService<IPoolGatewayLosses>, sp.GetRequiredService<ILogger<PoolSiloLossWatch>>()));
        services.AddSingleton<IPoolClientFactory, OrleansPoolClientFactory>();
        services.AddSingleton<PoolClients>();
        services.AddSingleton<IPoolClients>(sp => sp.GetRequiredService<PoolClients>());
        services.AddSingleton<IPoolClientRemovals>(sp => sp.GetRequiredService<PoolClients>());
        services.AddSingleton<IPoolClientWithdrawal>(sp => sp.GetRequiredService<PoolClients>());
        services.AddSingleton<IPoolClusterErasure, PoolClusterErasure>();
        services.AddSingleton<PoolDeleteLimit>();
        services.AddSingleton<IPoolClientFaultSource>(sp => sp.GetRequiredService<PoolClients>());
        services.AddSingleton<PoolClientSupervisor>();
        services.AddSingleton<IPoolClientIntake>(sp => sp.GetRequiredService<PoolClientSupervisor>());
        services.AddHostedService(sp => sp.GetRequiredService<PoolClientSupervisor>());
        services.AddPoolEnvelope();
        return services;
    }
}
