using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Tests.Shared;

internal static class GateAnnouncementFakes
{
    public static IServiceCollection AddGateAnnouncementFakes(this IServiceCollection services)
    {
        services.TryAddSingleton(Substitute.For<IDeviceModelAlerts>());
        return services;
    }
}
