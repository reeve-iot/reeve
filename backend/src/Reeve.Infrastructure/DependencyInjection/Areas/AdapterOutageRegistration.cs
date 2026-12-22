using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Singletons;
using Reeve.Infrastructure.Workloads.Gateway.Outage;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterAdapterOutage(IServiceCollection services)
    {
        services.AddScoped<IPluginInstanceRoster, EfPluginInstanceRoster>();
        services.AddSingleton<ISessionOutagePass, SessionOutagePass>();
        services.AddBackendSiloService<ISessionOutagePass>();
        services.AddHomeSingleton<IAdapterOutageGrain>();
    }
}
