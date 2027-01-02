using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.Automations;

internal static class AutomationFollowerRegistration
{
    public static IServiceCollection AddAutomationFollowers(this IServiceCollection services) =>
        services
            .AddFollower<AutomationsDomainGrain, DeviceRemoved, RemovedDeviceHolds>()
            .AddBusinessEvent<AutomationHoldCausesChanged>("automations.hold-causes-changed")
            .AddFollower<AutomationsDomainGrain, AutomationHoldCausesChanged, HeldAutomationCauses>();
}
