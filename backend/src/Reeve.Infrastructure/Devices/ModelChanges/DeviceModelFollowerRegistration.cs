using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BabyMonitor;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Scenes;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal static class DeviceModelFollowerRegistration
{
    public static IServiceCollection AddDeviceModelFollowers(this IServiceCollection services) =>
        services
            .AddBusinessEvent<DeviceModelChanged>("devices.model-changed")
            .AddFollower<AutomationsDomainGrain, DeviceModelChanged, AutomationModelFindings>()
            .AddFollower<ScenesDomainGrain, DeviceModelChanged, SceneModelFindings>()
            .AddFollower<EnergyDomainGrain, DeviceModelChanged, MeterModelFindings>()
            .AddFollower<BabyMonitorDomainGrain, DeviceModelChanged, BabyMonitorModelFindings>();
}
