using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PoolStreamsRegistration
{
    internal static IServiceCollection AddPoolStreams(this IServiceCollection services)
    {
        services.AddSingleton(sp => new PooledHandles(TimeProvider.System, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PooledHandles>>()));
        services.AddSingleton<IPooledInstanceCleanup>(sp => sp.GetRequiredService<PooledHandles>());
        return services;
    }
}
