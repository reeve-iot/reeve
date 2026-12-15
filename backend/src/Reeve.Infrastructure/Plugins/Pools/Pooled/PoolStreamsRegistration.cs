using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PoolStreamsRegistration
{
    internal static IServiceCollection AddPoolStreams(this IServiceCollection services)
    {
        services.AddSingleton(sp => new PooledHandles(sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<PooledHandles>>()));
        services.AddSingleton<IPooledBindingCleanup>(sp => sp.GetRequiredService<PooledHandles>());
        services.AddSingleton(sp => new PooledBlockForwarding(
            sp.GetRequiredService<IPoolHostRule>(),
            sp.GetRequiredService<Func<IRemotePlugins>>(),
            sp.GetRequiredService<IPoolTypeForward>,
            sp.GetRequiredService<PoolCallbackSessions>));
        services.AddSingleton<PooledBlockRuntime>();
        services.AddSingleton<IPoolTypeOperation>(sp => new ForwardedBlockExecution(
            sp.GetRequiredService<IServiceScopeFactory>(),
            pluginTypeId => sp.GetRequiredService<PooledPartsRegistrar>().CurrentOf(pluginTypeId),
            sp.GetRequiredService<IReplicaRequestRelay>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<IKnownSecretRegistry>()));
        services.AddSingleton<BlockHostEndpoints>();
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<BlockHostEndpoints>());
        services.AddSingleton<ScriptHostEndpoints>();
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<ScriptHostEndpoints>());
        services.AddSingleton<StorageHostEndpoints>();
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<StorageHostEndpoints>());
        services.AddSingleton(sp => new FeedHostEndpoints(
            sp.GetRequiredService<HostEndpoints>(),
            sp.GetRequiredService<PooledHandles>(),
            sp.GetRequiredService<PoolCalls>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<FeedHostEndpoints>>()));
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<FeedHostEndpoints>());
        services.AddSingleton(sp => new PooledTriggerArms(
            sp.GetRequiredService<IPoolReplicas>,
            sp.GetRequiredService<AutomationTriggerReloader>(),
            sp.GetRequiredService<IHostApplicationLifetime>(),
            sp.GetRequiredService<ILogger<PooledTriggerArms>>()));
        services.AddSingleton(sp => new PooledTriggerServices(
            sp.GetRequiredService<IPooledScopes>(),
            sp.GetRequiredService<PooledBindings>(),
            sp.GetRequiredService<IPoolReplicas>(),
            sp.GetRequiredService<IPoolAssignments>(),
            sp.GetRequiredService<PooledTriggerArms>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<PoolCalls>().Failures,
            sp.GetRequiredService<IPoolHostRefusals>()));
        services.AddSingleton(sp => new PooledAlertSubscribers(
            sp.GetRequiredService<IPooledScopes>(),
            sp.GetRequiredService<IPoolReplicas>,
            sp.GetRequiredService<IPoolAssignments>(),
            sp.GetRequiredService<IPoolHostRefusals>(),
            new PooledAlertForwarding(
                sp.GetRequiredService<IPoolHostRule>(),
                sp.GetRequiredService<Func<IRemotePlugins>>(),
                sp.GetRequiredService<IPoolTypeForward>),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton<IPooledAlertSubscribers>(sp => sp.GetRequiredService<PooledAlertSubscribers>());
        services.AddSingleton<IPoolTypeOperation>(sp => new ForwardedAlertDelivery(sp.GetRequiredService<IAlertSubscriberSlots>));
        services.AddSingleton<IPoolTypeOperation>(sp => new ForwardedPoolAssignment(sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddSingleton<TriggerHostEndpoints>();
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<TriggerHostEndpoints>());
        services.AddSingleton(sp => new CameraHostEndpoints(
            sp.GetRequiredService<HostEndpoints>(),
            sp.GetRequiredService<PooledHandles>()));
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<CameraHostEndpoints>());
        return services;
    }
}
