using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class CatalogueSteps
{
    public static IServiceCollection AddCatalogueSteps(this IServiceCollection services, IConfiguration configuration) => services;
}
