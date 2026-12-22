using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class HousekeepingSteps
{
    public static IServiceCollection AddHousekeepingSteps(this IServiceCollection services, IConfiguration configuration) => services;
}
