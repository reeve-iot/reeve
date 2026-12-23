using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class TriggerCatalogueRegistration
{
    public static IServiceCollection AddTriggerCatalogue(this IServiceCollection services)
    {
        services.AddSingleton<TriggerConfigProtector>();
        return services;
    }
}
