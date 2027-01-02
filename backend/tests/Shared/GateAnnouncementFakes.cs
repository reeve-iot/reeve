using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Generations;

namespace Reeve.Tests.Shared;

internal static class GateAnnouncementFakes
{
    public static IServiceCollection AddGateAnnouncementFakes(this IServiceCollection services)
    {
        services.TryAddSingleton(Substitute.For<IDeviceModelAlerts>());
        services.TryAddSingleton(Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>());
        services.AddSingleton(Substitute.For<IDeviceModelJobSignal>());
        services.TryAddSingleton<IConfigView<OpenAlertState>>(new SettableConfigView<OpenAlertState>());
        return services;
    }
}
