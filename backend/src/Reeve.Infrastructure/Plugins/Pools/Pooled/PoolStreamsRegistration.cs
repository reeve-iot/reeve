using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Clients;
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
        services.AddSingleton<PooledBlockRuntime>();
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
        services.AddSingleton<IPoolTypeReleases>(sp => new PoolTypeReleases(
            sp.GetRequiredService<Func<IPoolClientRoster>>(),
            sp.GetRequiredService<IPoolAssignments>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PoolTypeReleases>>()));
        services.AddSingleton<PooledTriggerArms>();
        services.AddSingleton(sp => new PooledTriggerServices(
            sp.GetRequiredService<ITypeScopes>(),
            sp.GetRequiredService<PooledBindings>(),
            sp.GetRequiredService<IPoolAssignments>(),
            sp.GetRequiredService<PooledTriggerArms>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<PoolCalls>().Failures));
        services.AddSingleton(sp => new PooledAlertSubscribers(
            sp.GetRequiredService<ITypeScopes>(),
            sp.GetRequiredService<IPoolAssignments>(),
            sp.GetRequiredService<Func<IPoolClientRoster>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton<IPooledAlertSubscribers>(sp => sp.GetRequiredService<PooledAlertSubscribers>());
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
