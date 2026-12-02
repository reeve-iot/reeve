using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PoolStreamsRegistration
{
    internal static IServiceCollection AddPoolStreams(this IServiceCollection services)
    {
        services.AddSingleton(sp => new PooledHandles(TimeProvider.System, sp.GetRequiredService<ILogger<PooledHandles>>()));
        services.AddSingleton<IPooledInstanceCleanup>(sp => sp.GetRequiredService<PooledHandles>());
        return services;
    }
}
