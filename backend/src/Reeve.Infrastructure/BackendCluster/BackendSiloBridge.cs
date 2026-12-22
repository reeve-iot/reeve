using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.BackendCluster;

internal static class BackendSiloBridge
{
    public static void Apply(IServiceCollection silo, IServiceProvider main, IEnumerable<Type> forwarded)
    {
        foreach (var serviceType in forwarded.Distinct())
        {
            silo.AddSingleton(serviceType, main.GetRequiredService(serviceType));
        }

        silo.AddSingleton<IApplicationScopes>(new ApplicationScopes(main.GetRequiredService<IServiceScopeFactory>()));
        silo.AddSingleton<IApplicationClock>(new ApplicationClock(main.GetRequiredService<TimeProvider>()));
    }
}
