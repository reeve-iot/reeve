using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Envelope;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal static class PoolSupervisionRegistration
{
    internal static IServiceCollection AddPoolSupervision(this IServiceCollection services)
    {
        services.AddSingleton(sp => new PooledProxies(sp.GetRequiredService<PluginRegistry>(), () => sp.GetRequiredService<GrainPoolCallers>(), sp.GetRequiredService<IConfigView<PluginConfig>>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<PoolEnsureSignal>();
        services.AddSingleton(sp => new PooledFeedScopes(sp.GetRequiredService<IConfigView<PluginConfig>>(), sp.GetRequiredService<PluginRegistry>()));
        services.AddSingleton<PoolBackoffResets>();
        services.AddSingleton<Func<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>>(sp => () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>());
        services.AddSingleton<Func<IPoolSupervisors>>(sp => () => sp.GetRequiredService<IPoolSupervisors>());
        services.AddSingleton<Func<IPoolObservationSink>>(sp => () => sp.GetRequiredService<IPoolObservationSink>());
        services.AddSingleton<IPoolSiloLiveness>(sp => new PoolSiloLiveness(
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolMembership>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IPoolOperations, PoolOperations>();
        services.AddSingleton<IPoolBindingReaper>(sp => new PoolBindingReaper(
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IInstanceSpecSource>(),
            () => sp.GetRequiredService<PoolHostObservers>(),
            instanceId => sp.GetRequiredService<PooledProxies>().StateOf(instanceId) is Reeve.PluginHost.Grains.InstanceState.Running running ? running.Incarnation : null,
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>().ReplicaId,
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IPooledInstances, PooledInstances>();
        services.AddSingleton(sp => new RegistryPooledTypeBuilds(
            sp.GetRequiredService<PluginRegistry>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPluginAssemblyHashes>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Files.IPluginFileLists>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Runtime.PluginRuntimeRecords>(),
            sp.GetRequiredService<IPoolAssignments>(),
            () => sp.GetRequiredService<PoolHostObservers>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeVerification>(),
            pluginTypeId => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar>().CurrentOf(pluginTypeId)?.AssemblyPath));
        services.AddSingleton<IPooledTypeBuilds>(sp => sp.GetRequiredService<RegistryPooledTypeBuilds>());
        services.AddSingleton<Func<Reeve.Infrastructure.Plugins.Pools.Files.IPooledTypePaths>>(sp => () => sp.GetRequiredService<RegistryPooledTypeBuilds>());
        services.AddSingleton<IPoolLossAlerts>(sp => new OpenPoolLossAlerts(sp.GetRequiredService<Reeve.Application.Alerts.IOpenAlertReader>()));
        services.AddSingleton<IPoolObservationSink>(sp => new PoolObservationApplier(
            () => sp.GetRequiredService<PluginInstanceManager>(),
            sp.GetRequiredService<IConfigView<PluginConfig>>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.DomainMetrics>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PoolObservationApplier>>()));
        return services;
    }

    internal static IServiceCollection AddPoolReconciler(this IServiceCollection services)
    {
        services.AddSingleton<IPoolSupervisors, ClusterPoolSupervisors>();
        services.AddSingleton<IPoolActivations, ClusterPoolActivations>();
        services.AddSingleton<IPoolHomes, ClusterPoolHomes>();
        services.AddSingleton<IPoolObserverRegistrations>(sp => sp.GetRequiredService<PoolObserverRegistrar>());
        services.AddSingleton<IPoolReregistrations>(sp => sp.GetRequiredService<PoolObserverRegistrar>());
        services.AddSingleton<IPoolGatewayLosses>(sp => new PoolGatewayLossReactions(
            sp.GetRequiredService<IPoolReregistrations>(),
            sp.GetRequiredService<IPooledInstances>(),
            sp.GetRequiredService<ILogger<PoolGatewayLossReactions>>()));
        services.AddHostedService<PoolInstanceReconciler>();
        services.AddHostedService<PooledFeedForwarder>();
        return services;
    }
}
