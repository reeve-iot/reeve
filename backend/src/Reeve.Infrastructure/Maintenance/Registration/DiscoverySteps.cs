using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class DiscoverySteps
{
    public static IServiceCollection AddDiscoverySteps(this IServiceCollection services, IConfiguration configuration)
    {
        var interval = configuration.GetSection(DiscoveryOptions.SectionName)
            .GetValue(nameof(DiscoveryOptions.IntervalSeconds), new DiscoveryOptions().IntervalSeconds);
        return services.AddMaintenanceStep<DiscoveryScanStep>(DiscoveryScanStep.Name, TimeSpan.FromSeconds(interval));
    }
}
