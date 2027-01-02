using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginInstanceFollowerRegistration
{
    public static IServiceCollection AddPluginInstanceFollowers(this IServiceCollection services) =>
        services
            .AddBusinessEvent<PluginInstanceRemoved>("plugins.instance-removed")
            .AddFollower<DevicesDomainGrain, PluginInstanceRemoved, RemovedPluginInstanceDevices>()
            .AddFollower<ExposureDomainGrain, PluginInstanceRemoved, RemovedPluginInstanceExposure>()
            .AddFollower<AlertsDomainGrain, PluginInstanceRemoved, RemovedPluginInstanceSinks>();
}
