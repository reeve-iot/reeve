using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class AutomationClockRegistration
{
    public static IServiceCollection AddAutomationClock(this IServiceCollection services)
    {
        return services;
    }
}
