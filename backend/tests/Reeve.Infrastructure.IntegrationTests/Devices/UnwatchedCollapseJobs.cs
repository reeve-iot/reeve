using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

internal static class UnwatchedCollapseJobs
{
    public static ICollapseStuckAlerts Create()
    {
        var alerts = Substitute.For<ICollapseStuckAlerts>();
        alerts.ClaimAsync(default!, default).ReturnsForAnyArgs(call => call.Arg<Func<Task<DeviceModelJob?>>>()());
        alerts.StoreAsync(default!, default, default!, default).ReturnsForAnyArgs(call => call.Arg<Func<Task>>()());
        return alerts;
    }
}
