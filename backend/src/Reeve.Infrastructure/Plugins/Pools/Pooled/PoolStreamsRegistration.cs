using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PoolStreamsRegistration
{
    internal static IServiceCollection AddPoolStreams(this IServiceCollection services)
    {
        services.AddSingleton(sp => new PooledHandles(TimeProvider.System, sp.GetRequiredService<ILogger<PooledHandles>>()));
        services.AddSingleton<IPooledInstanceCleanup>(sp => sp.GetRequiredService<PooledHandles>());
        services.AddSingleton<StorageHostEndpoints>();
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<StorageHostEndpoints>());
        return services;
    }
}
