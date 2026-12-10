using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class PluginPoolHostedServices
{
    internal static IServiceCollection AddPooledInstances(this IServiceCollection services)
    {
        services.AddSingleton<PooledBindings>();
        services.AddSingleton<HostEndpoints>();
        services.AddSingleton<PooledScopes>();
        services.AddSingleton<IPooledScopes>(sp => sp.GetRequiredService<PooledScopes>());
        services.AddSingleton<IMisplacedScopes>(sp => sp.GetRequiredService<PooledScopes>());
        return services;
    }

    internal static IServiceCollection AddPluginPoolHostedServices(this IServiceCollection services)
    {
        services.AddHostedService(sp => sp.GetRequiredService<DefaultPoolSupervisor>());
        services.AddHostedService(sp => sp.GetRequiredService<ExternalPoolSessions>());
        services.AddHostedService<PluginHostedService>();
        services.AddHostedService<PoolLossRecovery>();
        services.AddHostedService<PoolPublishRecovery>();
        return services;
    }
}
