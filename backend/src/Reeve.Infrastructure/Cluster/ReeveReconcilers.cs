using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Repositories.Reconciling;
using Reeve.Infrastructure.Security.Reconciling;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Utility.Reconciling;
using Reeve.Infrastructure.Workflows.Reconciling;
using Reeve.Infrastructure.Workloads.Reconciling;

namespace Reeve.Infrastructure.Cluster;

public static class ReeveReconcilers
{
    public static IReadOnlyList<Type> Declared { get; } =
    [
        typeof(PluginTypeStateReconciler),
        typeof(PluginInstanceStateReconciler),
        typeof(PluginGrantStateReconciler),
        typeof(PluginPoolStateReconciler),
        typeof(PluginPoolAssignmentStateReconciler),
        typeof(DeviceReconciler),
        typeof(AccessReconciler),
        typeof(HelperReconciler),
        typeof(AutomationReconciler),
        typeof(WorkflowReconciler),
        typeof(UtilityMeterReconciler),
        typeof(EgressReconciler),
        typeof(HomeReconciler),
        typeof(IndexesReconciler),
        typeof(OidcReconciler),
        typeof(ObjectStorageReconciler),
        typeof(MediaPlaneReconciler),
        typeof(WorkloadSettingsReconciler),
        typeof(MatterBridgeReconciler),
        typeof(AppliedSnapshotReconciler),
    ];
}
