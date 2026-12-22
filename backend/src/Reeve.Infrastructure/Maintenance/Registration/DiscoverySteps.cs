using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class DiscoverySteps
{
    public static IServiceCollection AddDiscoverySteps(this IServiceCollection services, IConfiguration configuration) => services;
}
