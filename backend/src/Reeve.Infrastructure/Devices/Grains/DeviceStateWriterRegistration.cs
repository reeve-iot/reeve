using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Devices.Grains;

internal static class DeviceStateWriterRegistration
{
    public static IServiceCollection AddDeviceStateWriter(this IServiceCollection services)
    {
        services.AddSingleton<DeviceStateWriter>();
        services.AddBackendSiloService<DeviceStateWriter>();
        services.AddSingleton<IAfterSiloStop>(provider => provider.GetRequiredService<DeviceStateWriter>());
        return services;
    }
}
