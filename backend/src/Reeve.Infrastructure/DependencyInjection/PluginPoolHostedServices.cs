using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class PluginPoolHostedServices
{
    internal static IServiceCollection AddPooledInstances(this IServiceCollection services)
    {
        services.AddSingleton<PooledBindings>();
        services.AddSingleton<HostEndpoints>();
        services.AddSingleton<IPooledScopes, PooledScopes>();
        return services;
    }

    internal static IServiceCollection AddPluginPoolHostedServices(this IServiceCollection services)
    {
        services.AddHostedService(sp => sp.GetRequiredService<DefaultPoolSupervisor>());
        services.AddHostedService<PooledPartsBootPass>();
        services.AddHostedService<PluginHostedService>();
        services.AddHostedService<PoolLossRecovery>();
        return services;
    }
}
