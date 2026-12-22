using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterPluginHolders(IServiceCollection services)
    {
        services.AddSingleton<PluginDeviceOwnershipIndex>();
        services.AddSingleton<IPluginDeviceOwnershipIndex>(sp => sp.GetRequiredService<PluginDeviceOwnershipIndex>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.HolderCalls.PluginConnectionLeases>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.HolderCalls.PluginHolderCallBudget>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.HolderCalls.IPluginLeaseHolderLookup>(sp =>
            new Reeve.Infrastructure.Plugins.Cluster.HolderCalls.ClusterSlotLeaseHolderLookup(
                new Lazy<Reeve.Cluster.IClusterSlots>(() => sp.GetRequiredService<Reeve.Cluster.IClusterSlots>())));
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Plugins.Cluster.HolderCalls.PluginHolderCalls>(
            sp, new Lazy<IPluginInstanceManager>(() => sp.GetRequiredService<IPluginInstanceManager>())));
        services.AddHostedService<Reeve.Infrastructure.Plugins.Cluster.HolderCalls.PluginHolderCallRelayHandler>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Supervision.IRemotePlugins>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Supervision.PooledProxies>());
        Reeve.Infrastructure.Plugins.Pools.Supervision.PoolSupervisionRegistration.AddPoolSupervision(services);
    }

    private static void RegisterPluginPools(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<Reeve.Infrastructure.Plugins.Pools.PluginPoolsOptions>()
            .Bind(configuration.GetSection(Reeve.Infrastructure.Plugins.Pools.PluginPoolsOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<Reeve.Infrastructure.Plugins.Pools.PluginPoolsOptions>, Reeve.Infrastructure.Plugins.Pools.PluginPoolsOptionsValidator>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolAssignments, Reeve.Infrastructure.Plugins.Pools.PoolAssignments>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.PoolAbsenceRule(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginRegistry>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolAssignments>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolClientRoster>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.External.PoolTokenRateLimiter>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.PoolFailures>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.PoolMembershipReadings>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPooledCopyRule, Reeve.Infrastructure.Plugins.Pools.PooledCopyRule>();
        services.AddPooledInstances();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginTypes(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginRegistry>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Catalogue.NativePluginCatalogue>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginFactories>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledCallBudgets>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.BaselineHostEndpoints>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.BaselineHostEndpoints>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints, Reeve.Infrastructure.Plugins.Pools.Pooled.DeviceHostEndpoints>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints>(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.WorkloadHostEndpoints(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.HostEndpoints>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPooledCopyRule>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints, Reeve.Infrastructure.Plugins.Pools.Pooled.DataHostEndpoints>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints, Reeve.Infrastructure.Plugins.Pools.Pooled.PeerHostEndpoints>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints>(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.Metrics.PooledPluginMeters(
            replicaId => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Envelope.PoolHostObservers>().PoolOf(replicaId),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Clients.IPoolMembership>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.Pools.Pooled.Metrics.PooledPluginMeters>>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints, Reeve.Infrastructure.Plugins.Pools.Files.PluginFilesHostEndpoints>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IInstanceSpecSource>(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledInstanceSpecs(
            () => sp.GetRequiredService<PluginInstanceManager>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.ManagerSpecRows(() => sp.GetRequiredService<PluginInstanceManager>()),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBindings>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Envelope.PoolHostObservers>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolAssignments>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeJudge>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledInstanceSpecs>>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints>(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.InstanceSpecHostEndpoints(sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IInstanceSpecSource>()));
        Reeve.Infrastructure.Plugins.Pools.Egress.PoolEgressRegistration.AddPoolEgress(services);
        Reeve.Infrastructure.Plugins.Pools.Pooled.PoolStreamsRegistration.AddPoolStreams(services);
        services.AddPluginPoolHostedServices();
    }

    private static void RegisterPoolPlacements(IServiceCollection services)
    {
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolPlacements, Reeve.Infrastructure.Plugins.Pools.PoolPlacements>();
        services.AddSingleton<Func<Reeve.Infrastructure.Plugins.Pools.Supervision.IRemotePlugins>>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Supervision.IRemotePlugins>);
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.PoolRuntimeReader>();
        services.AddScoped<Reeve.Infrastructure.Plugins.Pools.PluginPoolService>();
        services.AddScoped<Reeve.Application.Plugins.IPluginPoolService>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PluginPoolService>());
    }
}
