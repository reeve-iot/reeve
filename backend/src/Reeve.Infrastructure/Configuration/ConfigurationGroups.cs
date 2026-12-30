using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Alerts.Reconciling;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.BabyMonitor.Reconciling;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Devices.Live;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Geofences.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.Notifications;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Plugins.Live;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Repositories.Reconciling;
using Reeve.Infrastructure.Security.Reconciling;
using Reeve.Infrastructure.Utility.Reconciling;
using Reeve.Infrastructure.Workflows.Reconciling;
using Reeve.Infrastructure.Workloads.Deployments;
using Reeve.Infrastructure.Workloads.HostSettings;

namespace Reeve.Infrastructure.Configuration;

public static class ConfigurationGroups
{
    public static IServiceCollection AddConfigurationGroups(this IServiceCollection services) => services
        .AddPluginConfigGroup()
        .AddDeviceConfigGroup()
        .AddAccessConfigGroup()
        .AddHelpersConfigGroup()
        .AddAutomationsConfigGroup()
        .AddMatterConfigGroup()
        .AddEgressConfigGroup()
        .AddUtilityMetersConfigGroup()
        .AddHomeConfigGroup()
        .AddIndexesConfigGroup()
        .AddSignInConfigGroup()
        .AddObjectStorageConfigGroup()
        .AddMediaPlaneConfigGroup()
        .AddWorkloadsConfigGroup()
        .AddWorkflowsConfigGroup()
        .AddAlertsConfigGroup()
        .AddDeploymentsConfigGroup()
        .AddDeliveriesConfigGroup()
        .AddUpkeepConfigGroup()
        .AddReferencesConfigGroup()
        .AddGeofencesConfigGroup()
        .AddBabyMonitorConfigGroup();
}
