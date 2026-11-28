using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Alerts;

namespace Reeve.Infrastructure.Alerts;

public static class AlertStoreRegistration
{
    public static IServiceCollection AddAlertStore(this IServiceCollection services)
    {
        services.AddSingleton<AlertRaiseBuffer>();
        services.AddScoped<EfAlertRegistry>();
        services.AddKeyedScoped<IAlertRegistry>(CoalescingAlertRegistry.StoreKey,
            (sp, _) => sp.GetRequiredService<EfAlertRegistry>());
        services.AddSingleton<CoalescingAlertRegistry>();
        services.AddSingleton<IAlertRegistry>(sp => sp.GetRequiredService<CoalescingAlertRegistry>());
        services.TryAddSingleton<IAlertChangeNotifier, NoAlertChangeNotifier>();
        services.AddScoped<IAlertLookup, EfAlertLookup>();
        return services;
    }
}
