using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Devices.Live;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Live;

internal static class DeviceSnapshotServices
{
    public static IServiceCollection AddDeviceSnapshot(this IServiceCollection services, string connectionString) => services
        .AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:PrimaryDatabase"] = connectionString })
            .Build())
        .AddSingleton(TimeProvider.System)
        .AddSingleton<ConfigurationDatabase>()
        .AddSingleton<IConfigChanges, ConfigChanges>()
        .AddSingleton(sp => new ConfigChangeInterceptor(
            sp.GetRequiredService<IConfigChanges>, sp.GetRequiredService<ILogger<ConfigChangeInterceptor>>()))
        .AddSingleton<DeviceAccessChangeSource>()
        .AddSingleton<MatterBridgeStateSignal>()
        .AddSingleton<PluginDeviceOwnershipIndex>()
        .AddDeviceConfigGroup();
}
