using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterAdapterOutage(IServiceCollection services)
    {
        services.AddScoped<IPluginInstanceRoster, EfPluginInstanceRoster>();
        services.AddSingleton<ISessionOutagePass, SessionOutagePass>();
    }
}
