using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Geofences.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Live;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public static class DeviceFollowUpsRegistration
{
    public static IServiceCollection AddDeviceFollowUps(this IServiceCollection services)
    {
        services.AddSingleton<DeviceFollowUpsRequest>();
        services.AddConfigReaction<DeviceState>(sp => Ask<DeviceState>(sp));
        services.AddConfigReaction<ReferenceState>(sp => Ask<ReferenceState>(sp));
        services.AddConfigReaction<AutomationState>(sp => Ask<AutomationState>(sp));
        services.AddConfigReaction<HelperState>(sp => Ask<HelperState>(sp));
        services.AddConfigReaction<GeofenceState>(sp => Ask<GeofenceState>(sp));
        services.AddConfigReaction<PluginConfig>(sp =>
            PluginConfigGroup.OnChangeOf(config => config.Types, Ask<PluginConfig>(sp)));
        services.AddSingleton<DeploymentAlertsAtStart>();
        services.AddSingleton<IHostedService, HomeFollowUpsWorker>();
        return services;
    }

    private static Func<TState, CancellationToken, Task> Ask<TState>(IServiceProvider services)
    {
        var request = services.GetRequiredService<DeviceFollowUpsRequest>();
        return (_, _) => request.AskAsync();
    }
}
