using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Locations;
using Reeve.Infrastructure.Locations;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class LocationsRegistration
{
    public static IServiceCollection AddLocations(this IServiceCollection services)
    {
        services.AddScoped<ILocationService, LocationService>();
        return services;
    }
}
