using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Helpers;

namespace Reeve.Infrastructure.Alerts.Following;

internal static class HomeAlertRegistration
{
    public static IServiceCollection AddHomeAlertFollowers(this IServiceCollection services)
    {
        services.AddBusinessEvent<MissingReferencesChanged>("references.missing-changed");
        services.AddBusinessEvent<ObjectRemoved>("objects.removed");
        services.AddDirectBusinessEvent<ObjectRenamed>("objects.renamed");
        services.AddBusinessEvent<HomeLocationChanged>("home.location-changed");
        services.AddBusinessEvent<SunTriggersChanged>("automations.sun-triggers-changed");
        services.AddBusinessEvent<PluginTypeChanged>("plugins.type-changed");
        services.AddBusinessEvent<WorkflowFactsChanged>("workflows.facts-changed");
        services.AddBusinessEvent<CollapseJobChanged>("devices.collapse-job-changed");
        services.AddBusinessEvent<KeptDeviceChanged>("devices.kept-device-changed");

        services.AddScoped<MissingReferenceAlerts>();
        services.AddScoped<HelperReferenceAlerts>();
        services.AddScoped<SunTriggerLocationAlert>();
        services.AddScoped<ScriptPluginAlert>();
        services.AddScoped<CalledRunPolicyAlert>();
        services.AddScoped<CollapseStuckAlerts>();
        services.AddScoped<DeviceKeptForMetersAlerts>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.ICollapseStuckAlerts>(provider =>
            provider.GetRequiredService<CollapseStuckAlerts>());

        services.AddFollower<AlertsDomainGrain, MissingReferencesChanged, MissingReferenceAlerts>();
        services.AddFollower<AlertsDomainGrain, ObjectRemoved, MissingReferenceAlerts>();
        services.AddFollower<AlertsDomainGrain, DeviceRemoved, MissingReferenceAlerts>();
        services.AddFollower<AlertsDomainGrain, AutomationHoldsChanged, MissingReferenceAlerts>();
        services.AddFollower<AlertsDomainGrain, AutomationHoldsChanged, SunTriggerLocationAlert>();
        services.AddFollower<AlertsDomainGrain, HomeLocationChanged, SunTriggerLocationAlert>();
        services.AddFollower<AlertsDomainGrain, SunTriggersChanged, SunTriggerLocationAlert>();
        services.AddFollower<AlertsDomainGrain, PluginTypeChanged, ScriptPluginAlert>();
        services.AddFollower<AlertsDomainGrain, WorkflowFactsChanged, ScriptPluginAlert>();
        services.AddFollower<AlertsDomainGrain, WorkflowFactsChanged, CalledRunPolicyAlert>();
        services.AddFollower<AlertsDomainGrain, CollapseJobChanged, CollapseStuckAlerts>();
        services.AddFollower<AlertsDomainGrain, ObjectRenamed, RenamedObjectAlerts>();
        services.AddFollower<AlertsDomainGrain, KeptDeviceChanged, DeviceKeptForMetersAlerts>();
        services.AddFollower<AlertsDomainGrain, DeviceRemoved, DeviceKeptForMetersAlerts>();
        return services;
    }
}
