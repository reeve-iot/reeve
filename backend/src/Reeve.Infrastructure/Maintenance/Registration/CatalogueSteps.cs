using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Repositories.Sync;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class CatalogueSteps
{
    public static IServiceCollection AddCatalogueSteps(this IServiceCollection services, IConfiguration configuration) =>
        services
            .AddSingleton<CatalogueMemory>()
            .AddMaintenanceStep<CatalogueStep>(CatalogueStep.Name, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));
}
