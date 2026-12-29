using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal static class PoolSupervisionRegistration
{
    internal static IServiceCollection AddPoolSupervision(this IServiceCollection services)
    {
        services.AddSingleton(sp => new PooledProxies(sp.GetRequiredService<PluginRegistry>(), () => sp.GetRequiredService<GrainPoolCallers>(), sp.GetRequiredService<IConfigView<PluginConfig>>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp =>
        {
            var signal = new PoolEnsureSignal();
            sp.GetRequiredService<PluginRegistry>().Changed += _ => signal.Notify();
            return signal;
        });
        services.AddSingleton(sp => new PooledFeedScopes(sp.GetRequiredService<IConfigView<PluginConfig>>(), sp.GetRequiredService<PluginRegistry>()));
        services.AddBackendCluster();
        services.AddSingleton<IPoolApplies, PoolApplies>();
        services.AddSingleton<Func<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>>(sp => () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>());
        services.AddSingleton<Func<IPoolSupervisors>>(sp => () => sp.GetRequiredService<IPoolSupervisors>());
        services.AddSingleton<Func<IPoolObservationSink>>(sp => () => sp.GetRequiredService<IPoolObservationSink>());
        services.AddSingleton<IPoolSiloLiveness>(sp => new PoolSiloLiveness(
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolMembership>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IPoolOperations, PoolOperations>();
        services.AddSingleton(sp => new PoolViewerCutoff(
            () => sp.GetRequiredService<PooledBindings>(), () => sp.GetRequiredService<PoolHostObservers>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IPooledInstances, PooledInstances>();
        services.AddSingleton(sp => new RegistryPooledTypeBuilds(
            sp.GetRequiredService<PluginRegistry>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Builds.IPluginBuilds>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Builds.IInstalledPluginBuilds>(),
            sp.GetRequiredService<IPoolAssignments>(),
            () => sp.GetRequiredService<PoolHostObservers>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeVerification>(),
            pluginTypeId => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar>().CurrentOf(pluginTypeId)?.Build));
        services.AddSingleton<IPooledTypeBuilds>(sp => sp.GetRequiredService<RegistryPooledTypeBuilds>());
        services.AddSingleton<Func<Reeve.Infrastructure.Plugins.Pools.Files.IServedPluginBuilds>>(sp => () => sp.GetRequiredService<RegistryPooledTypeBuilds>());
        services.AddSingleton<IPoolLossAlerts>(sp => new OpenPoolLossAlerts(
            sp.GetRequiredService<Reeve.Application.Alerts.IOpenAlertReader>(),
            sp.GetRequiredService<Reeve.Application.Generations.IConfigView<Reeve.Application.Alerts.OpenAlertState>>()));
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
        services.AddSingleton<IPoolObserverRegistrations>(sp => sp.GetRequiredService<PoolObserverRegistrar>());
        services.AddSingleton<IPoolReregistrations>(sp => sp.GetRequiredService<PoolObserverRegistrar>());
        services.AddSingleton<IPoolGatewayLosses>(sp => new PoolGatewayLossReactions(
            sp.GetRequiredService<IPoolReregistrations>(),
            sp.GetRequiredService<IPooledInstances>(),
            sp.GetRequiredService<ILogger<PoolGatewayLossReactions>>()));
        services.AddBackendSiloService<IPoolClientRoster>();
        services.AddBackendSiloService<IPoolSupervisors>();
        services.AddBackendSiloService<IPooledTypeBuilds>();
        services.AddBackendSiloService<IConfigView<PluginConfig>>();
        services.AddSingleton<PoolCopySearch>();
        services.AddBackendSiloService<PoolCopySearch>();
        services.AddHostedService<PoolInstanceReconciler>();
        services.AddHostedService<PooledFeedForwarder>();
        return services;
    }
}
