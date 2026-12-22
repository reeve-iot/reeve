using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Mdns;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterDiscovery(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<DiscoveryOptions>()
            .Bind(configuration.GetSection(DiscoveryOptions.SectionName));

        services.AddSingleton<IDiscoveryProvider, MdnsDiscoveryProvider>();


        services.AddSingleton<Reeve.Infrastructure.Discovery.SessionDiscoveryCandidateProvider>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadDiscoveryCandidateSink>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Discovery.SessionDiscoveryCandidateProvider>());
        services.AddSingleton<IDiscoveryProvider>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Discovery.SessionDiscoveryCandidateProvider>());

        services.AddSingleton<DiscoveryService>();
        services.AddHostedService(sp => sp.GetRequiredService<DiscoveryService>());

        services.AddReeveJob<DiscoveryCleanupJob>(DiscoveryCleanupJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services.AddScoped<Reeve.Application.Discovery.INodeHardwareInventoryStore,
            Reeve.Infrastructure.Discovery.NodeHardwareInventoryStore>();
        services.AddScoped<Reeve.Infrastructure.Discovery.HardwareInventoryIngestor>();
    }
}
