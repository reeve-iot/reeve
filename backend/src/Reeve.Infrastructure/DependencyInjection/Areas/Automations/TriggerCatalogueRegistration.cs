using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class TriggerCatalogueRegistration
{
    public static IServiceCollection AddTriggerCatalogue(this IServiceCollection services)
    {
        services.AddSingleton(sp => new TriggerConfigProtector(
            sp.GetRequiredService<IDataProtectionProvider>(),
            () => sp.GetRequiredService<TriggerPluginRegistry>(),
            sp.GetRequiredService<ILogger<TriggerConfigProtector>>(),
            sp.GetRequiredService<IKnownSecretRegistry>()));
        return services;
    }
}
