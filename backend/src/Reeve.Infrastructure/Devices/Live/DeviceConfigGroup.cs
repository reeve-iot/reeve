using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Infrastructure.Devices.Live;

public static class DeviceConfigGroup
{
    public static IServiceCollection AddDeviceConfigGroup(this IServiceCollection services) => services
        .AddConfigSnapshot<List<DeviceRow>, DeviceState>(
            ConfigGroup.Devices,
            (read, ct) => DeviceStateLoader.LoadAsync(read.Db, null, ct),
            (rows, previous) => DeviceState.Load(rows, previous))
        .AddConfigReaction<DeviceState>(sp =>
        {
            var changes = sp.GetRequiredService<DeviceAccessChangeSource>();
            var matter = sp.GetRequiredService<MatterBridgeStateSignal>();
            DeviceState? announced = null;
            return (state, _) =>
            {
                try
                {
                    if (announced?.HasSameDevicesAs(state) != true)
                    {
                        changes.Raise();
                    }
                }
                finally
                {
                    matter.Raise();
                }

                announced = state;
                return Task.CompletedTask;
            };
        });
}
