namespace Reeve.Domain.Permissions;

public static class PermissionCodes
{
    public const string RoomsView = "rooms.view";
    public const string RoomsManage = "rooms.manage";
    public const string DevicesView = "devices.view";
    public const string DevicesControl = "devices.control";
    public const string DevicesManage = "devices.manage";
    public const string UsersManage = "users.manage";
    public const string RolesManage = "roles.manage";
    public const string PermissionsView = "permissions.view";
    public const string IntegrationsManage = "integrations.manage";
    public const string SecretsBind = "secrets.bind";
    public const string IntegrationsRead = "integrations.read";
    public const string IntegrationsView = "integrations.view";
    public const string AuditView = "audit.view";
    public const string AutomationsManage = "automations.manage";
    public const string ScenesManage = "scenes.manage";
    public const string ScenesControl = "scenes.control";
    public const string HomeManage = "home.manage";
    public const string LocationsView = "locations.view";
    public const string UtilityView = "utility.view";
    public const string UtilityManage = "utility.manage";
    public const string DashboardsView = "dashboards.view";
    public const string DashboardsEdit = "dashboards.edit";
    public const string DashboardsManage = "dashboards.manage";
    public const string NotificationsSend = "notifications.send";
    public const string BlueprintsRepositoriesManage = "blueprints.repositories.manage";
    public const string BlueprintsInstall = "blueprints.install";
    public const string WidgetsRepositoriesManage = "widgets.repositories.manage";
    public const string WidgetsInstall = "widgets.install";
    public const string WorkflowsVersionsRollback = "workflows.versions.rollback";

    public const string WorkflowsScripting = "workflows.scripting";
    public const string HelpersManage = "helpers.manage";

    public const string WorkloadsApprove = "workloads.approve";

    public const string DevicesOnboard = "devices.onboard";

    public const string EgressView = "egress.view";

    public const string EgressManage = "egress.manage";

    public const string GeofencesView = "geofences.view";

    public const string GeofencesManage = "geofences.manage";

    public const string CamerasMediaView = "cameras.media.view";

    public const string CamerasMediaManage = "cameras.media.manage";

    public const string BabyMonitorManage = "babymonitor.manage";

    public static readonly IReadOnlyCollection<string> All =
    [
        RoomsView,
        RoomsManage,
        DevicesView,
        DevicesControl,
        DevicesManage,
        UsersManage,
        RolesManage,
        PermissionsView,
        IntegrationsManage,
        SecretsBind,
        IntegrationsRead,
        IntegrationsView,
        AuditView,
        AutomationsManage,
        ScenesManage,
        ScenesControl,
        HomeManage,
        LocationsView,
        UtilityView,
        UtilityManage,
        DashboardsView,
        DashboardsEdit,
        DashboardsManage,
        NotificationsSend,
        BlueprintsRepositoriesManage,
        BlueprintsInstall,
        WidgetsRepositoriesManage,
        WidgetsInstall,
        WorkflowsVersionsRollback,
        WorkflowsScripting,
        HelpersManage,
        WorkloadsApprove,
        DevicesOnboard,
        EgressView,
        EgressManage,
        GeofencesView,
        GeofencesManage,
        CamerasMediaView,
        CamerasMediaManage,
        BabyMonitorManage,
    ];

    public static readonly IReadOnlyList<string> IntegrationViewers = [IntegrationsView, IntegrationsManage];

    public static readonly IReadOnlyList<string> HelperReaders = [HelpersManage, DashboardsView];

    public static readonly IReadOnlyList<string> DeviceReaders = [DevicesView, DevicesControl];
}
