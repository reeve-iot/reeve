using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class TriggerMatchingRegistration
{
    public static IServiceCollection AddTriggerMatching(this IServiceCollection services)
    {
        services.AddSingleton<IDeviceStateWriteFeed>(sp => sp.GetRequiredService<InfrastructureDeviceStateFeed>());
        services.AddSingleton<AutomationTriggerIndexes>();
        services.AddHostedService<TriggerFeedSubscriber>();
        return services;
    }
}
