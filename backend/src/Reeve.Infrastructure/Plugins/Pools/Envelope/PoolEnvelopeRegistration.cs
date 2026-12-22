using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;

namespace Reeve.Infrastructure.Plugins.Pools.Envelope;

internal static class PoolEnvelopeRegistration
{
    internal static IServiceCollection AddPoolEnvelope(this IServiceCollection services)
    {
        services.AddSingleton(sp => new PoolHostObservers(sp.GetServices<IPoolHostEndpoints>, sp.GetRequiredService<IReplicaIdentity>().ReplicaId, sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton<GrainPoolCallers>();
        services.AddSingleton<IPoolClientRoster>(sp => sp.GetRequiredService<PoolClients>());
        services.AddSingleton(sp => new PoolObserverRegistrar(
            sp.GetRequiredService<IPoolClientRoster>(),
            sp.GetRequiredService<IPoolClientRemovals>(),
            sp.GetRequiredService<PoolHostObservers>(),
            sp.GetRequiredService<IReplicaIdentity>(),
            sp.GetRequiredService<ReplicaProcessIdentity>(),
            sp.GetRequiredService<Reeve.Infrastructure.Automations.AutomationTriggerReloader>(),
            () => sp.GetRequiredService<PoolEgressProxy>().AdvertisedEndPoint,
            sp.GetRequiredService<IReplicaPhase>(),
            sp.GetRequiredService<IBackendReplicas>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PoolObserverRegistrar>>()));
        services.AddHostedService(sp => sp.GetRequiredService<PoolObserverRegistrar>());
        services.AddPoolReconciler();
        return services;
    }
}
