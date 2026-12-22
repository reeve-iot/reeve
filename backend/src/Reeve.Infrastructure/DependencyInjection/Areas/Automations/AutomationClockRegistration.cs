using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations.Clock;
using Reeve.Infrastructure.BackendCluster.Singletons;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class AutomationClockRegistration
{
    public static IServiceCollection AddAutomationClock(this IServiceCollection services)
    {
        services.AddSingleton<IClockTriggerReader, ClockTriggerReader>();
        services.AddSingleton<ClockAlerts>();
        services.AddSingleton<AutomationClock>();
        services.AddSingleton<HelperClock>();
        services.AddHomeSingleton<IAutomationClock>();
        return services;
    }
}
