using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal static class PoolEgressRegistration
{
    internal static IServiceCollection AddPoolEgress(this IServiceCollection services)
    {
        services.AddSingleton<PoolEgressGrants>();
        services.AddSingleton<IPooledBindingCleanup>(sp => sp.GetRequiredService<PoolEgressGrants>());
        services.AddSingleton(sp => new PoolInstanceCredentials(
            sp.GetRequiredService<IDataProtectionProvider>(),
            sp.GetRequiredService<IPooledInstanceHosts>,
            sp.GetRequiredService<PoolEgressGrants>()));
        services.AddSingleton(sp => new PoolEgressProxy(
            sp.GetRequiredService<PoolEgressGrants>(),
            sp.GetRequiredService<PoolInstanceCredentials>(),
            sp.GetRequiredService<SsrfGuard>(),
            sp.GetRequiredService<IOptions<SsrfGuardOptions>>(),
            sp.GetRequiredService<IOptions<PluginPoolsOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PoolEgressProxy>>()));
        services.AddHostedService(sp => sp.GetRequiredService<PoolEgressProxy>());
        services.AddSingleton<PoolEgressAccess>();
        services.AddSingleton<EgressHostEndpoints>();
        services.AddSingleton<IPoolHostEndpoints>(sp => sp.GetRequiredService<EgressHostEndpoints>());
        return services;
    }
}
