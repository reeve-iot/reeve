using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;

namespace Reeve.Domain.Alerts;

public enum AlertLifecycle { Condition, Event }

public enum AlertBox { PluginsAndWorkloads, Security, Cluster, AutomationsAndDevices }

public enum AlertSubjectType { Device, Automation, Scene, Workflow }

public sealed record AlertKindDefinition(
    string Code,
    string DisplayName,
    IReadOnlyList<string> FingerprintParameters,
    IReadOnlyList<string> OptionalFingerprintParameters,
    IssueSeverity? Severity,
    AlertLifecycle Lifecycle,
    string MessageTemplate,
    string? RetiredSubjectMessageTemplate,
    string? FixRoute,
    string? DocumentationPath,
    string ViewPermission,
    string ActPermission,
    string BoxId,
    string? SubjectAccessParameter,
    bool HighRate = false,
    string? RelocationSuffix = null)
{
    public AlertBox Box => StatusBoxCatalog.AreaOf(BoxId);

    public AlertSubjectType? SubjectType => SubjectAccessParameter switch
    {
        null => null,
        "deviceId" => AlertSubjectType.Device,
        "automationId" => AlertSubjectType.Automation,
        "sceneId" => AlertSubjectType.Scene,
        "workflowId" => AlertSubjectType.Workflow,
        _ => throw new ArgumentException($"Alert kind '{Code}' names a subject '{SubjectAccessParameter}' that has no access rule.")
    };
}

public static class AlertKindCatalog
{
    private const string PluginInstanceIdParameter = "pluginInstanceId";
    private const string ReplicaParameter = "replica";
    private const string AutomationIdParameter = "automationId";
    private const string DeviceIdParameter = "deviceId";
    private const string ClusterRoute = "/app/system/cluster";
    private const string AutomationRoute = "/app/automations/{automationId}";
    private const string DeviceRoute = "/app/devices/{deviceId}";
    private const string DevicesBox = "devices";
    private const string ClusterBox = "cluster";
    private const string AutomationsBox = "automations";
    private const string PluginsBox = "plugins";
    private const string RemovedDevicesDocs = "docs/operations/troubleshooting.md#removed-devices";

    private static AlertKindDefinition Kind(string code, string displayName, string[] parameters, IssueSeverity? severity, AlertLifecycle lifecycle,
        string message, string? route, string? docs, string view, string? act = null, string? box = null,
        string? subjectAccessParameter = null, string[]? optionalParameters = null, string? retiredMessage = null, bool highRate = false, string? relocationSuffix = null) =>
        highRate && lifecycle != AlertLifecycle.Event
            ? throw new ArgumentException($"Alert kind '{code}' is high-rate but not an event; only events may be coalesced.", nameof(highRate))
            : new(code, displayName, parameters, optionalParameters ?? [], severity, lifecycle, message, retiredMessage, route, docs, view, act ?? view,
                box is not null && StatusBoxCatalog.IsKnown(box) ? box : throw new ArgumentException($"Alert kind '{code}' must name the status box that shows it.", nameof(box)),
                subjectAccessParameter, highRate, relocationSuffix);

    public static IReadOnlyDictionary<string, AlertKindDefinition> All { get; } = Build();

    private static Dictionary<string, AlertKindDefinition> Build()
    {
        AlertKindDefinition[] kinds =
        [
            Kind("plugin.issue", "Plugin issue", [PluginInstanceIdParameter, "code", "subject"], null, AlertLifecycle.Condition, "{message}", "/app/admin/plugins/{pluginInstanceId}/diagnostics", "docs/reference/repairs.md", PermissionCodes.IntegrationsManage, optionalParameters: ["subject"], box: PluginsBox),
            Kind("plugin.secret_unreadable", "Plugin secret unreadable", [PluginInstanceIdParameter], IssueSeverity.Error, AlertLifecycle.Condition, "'{instance}' cannot start: a secret reference does not resolve.", "/app/admin/integrations/secrets", "docs/architecture/security/secrets-and-audit.md", PermissionCodes.IntegrationsManage, PermissionCodes.SecretsBind, box: PluginsBox),
            Kind("plugin.load_fault", "Plugin failed to start", [PluginInstanceIdParameter], IssueSeverity.Error, AlertLifecycle.Condition, "'{instance}' failed to start on {replicas}: {reason}.", "/app/admin/plugins/{pluginInstanceId}/diagnostics", null, PermissionCodes.IntegrationsManage, box: PluginsBox),
            Kind("plugin.pool_not_connected", "Plugin pool not available", ["poolId"], IssueSeverity.Error, AlertLifecycle.Condition, "{reason}", "/app/admin/plugin-pools/{poolId}", null, PermissionCodes.IntegrationsManage, box: PluginsBox),
            Kind("plugin.pool_degraded", "Plugin pool runs fewer replicas than configured", ["poolId"], IssueSeverity.Warning, AlertLifecycle.Condition, "Pool '{pool}' runs {active} of {replicas} replicas.", "/app/admin/plugin-pools/{poolId}", null, PermissionCodes.IntegrationsManage, box: PluginsBox),
            Kind("workload.diagnostic", "Workload diagnostic", [PluginInstanceIdParameter, "code"], null, AlertLifecycle.Condition, "{message}", "/app/admin/plugins/{pluginInstanceId}/deployment", null, PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove, box: "workloads"),
            Kind("workload.rollback_failed", "Workload rollback failed", [PluginInstanceIdParameter, "code"], null, AlertLifecycle.Condition, "{message}", "/app/admin/plugins/{pluginInstanceId}/deployment", null, PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove, box: "workloads"),
            Kind("workload.volumes_awaiting_decision", "Workload volumes awaiting a decision", ["volumeId"], IssueSeverity.Warning, AlertLifecycle.Condition, "Retained volume '{name}' is detached and awaits a decision.", "/app/admin/integrations/workload-orchestrator", null, PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove, box: "workloads"),
            Kind("egress.denied", "Egress connection refused", ["subsystem", PluginInstanceIdParameter, "host", "port"], IssueSeverity.Error, AlertLifecycle.Event, "{subject} was refused a connection to {host}:{port}: {reason}.", "/app/admin/egress", null, PermissionCodes.EgressView, PermissionCodes.EgressManage, box: "egress", optionalParameters: [PluginInstanceIdParameter], highRate: true),
            Kind("tls.certificate_rejected", "TLS certificate rejected", ["subsystem", "host", "issuer"], IssueSeverity.Error, AlertLifecycle.Event, "{subsystem} refused the certificate of {host} issued by '{issuer}': {reason}.", null, "docs/operations/configuration.md", PermissionCodes.HomeManage, box: "certificates", highRate: true),
            Kind("secrets.provider_unhealthy", "Secret provider unhealthy", ["providerId"], IssueSeverity.Error, AlertLifecycle.Condition, "Secret provider '{id}' is unhealthy on {replicas}: {reason}.", "/app/admin/integrations/secrets", null, PermissionCodes.SecretsBind, box: "secrets"),
            Kind("secrets.references_unresolved", "Secret references unresolved", [], IssueSeverity.Warning, AlertLifecycle.Condition, "{n} secret references do not resolve.", "/app/admin/integrations/secrets?tab=stored", null, PermissionCodes.SecretsBind, box: "secrets"),
            Kind("background.step_failing", "Background work failing", ["step"], IssueSeverity.Warning, AlertLifecycle.Condition, "The background work '{step}' has been failing for more than an hour: {reason}", ClusterRoute, "docs/reference/alerts.md", PermissionCodes.HomeManage, box: ClusterBox),
            Kind("events.not_delivered", "Event not delivered", ["event", "domain"], IssueSeverity.Error, AlertLifecycle.Condition, "The event '{event}' cannot be handled by '{domain}': {reason}. Reeve keeps the event and tries again at least every 5 minutes. Remove the cause the error names; the backend log holds its details.", ClusterRoute, "docs/reference/alerts.md", PermissionCodes.HomeManage, box: ClusterBox),
            Kind("configuration.invalid", "Managed configuration refused", ["feature", ReplicaParameter], IssueSeverity.Error, AlertLifecycle.Condition, "The managed configuration of '{feature}' is invalid on replica {replica}: {reason}.", null, "docs/operations/managed-configuration.md", PermissionCodes.HomeManage, box: ClusterBox),
            Kind("configuration.pending", "Declared configuration not applied", ["feature", ReplicaParameter], IssueSeverity.Warning, AlertLifecycle.Condition, "The declared configuration of '{feature}' is not applied: {reason}.", null, "docs/operations/managed-configuration.md#declared-workload-settings", PermissionCodes.HomeManage, box: ClusterBox, optionalParameters: [ReplicaParameter]),
            Kind("configuration.not_loaded", "Configuration cannot be loaded", ["group"], null, AlertLifecycle.Condition, "The configuration group {group} cannot be loaded on {replicas}. A replica in that state works with the last state it loaded and refuses what needs the group if it never loaded one; its log names the error.", ClusterRoute, null, PermissionCodes.HomeManage, box: ClusterBox),
            Kind("automation.disabled", "Automation on hold", [AutomationIdParameter], IssueSeverity.Error, AlertLifecycle.Condition, "Automation '{name}' is on hold: {reason}.", AutomationRoute, null, PermissionCodes.AutomationsManage, box: AutomationsBox, subjectAccessParameter: AutomationIdParameter),
            Kind("workflow.scripting_switched_off", "Workflow not started: scripting is off", ["workflowId"], IssueSeverity.Warning, AlertLifecycle.Event, "Workflow '{name}' was not started: it holds a C# script block, or calls a workflow that does, and the deployment turned C# scripting off ({setting} is false). It stays stored and is not changed.", "/app/workflows?edit={workflowId}", "docs/operations/managed-configuration.md#turning-the-script-block-off", PermissionCodes.AutomationsManage, box: AutomationsBox, subjectAccessParameter: "workflowId"),
            Kind("workflow.script_plugin_missing", "C# Script plugin not installed", [], IssueSeverity.Warning, AlertLifecycle.Condition, "Workflows holding the C# Script block: {n}; they do not run until the plugin C# Script (csharp-script) is installed from the plugin catalogue.", "/app/admin/plugin-marketplace", "docs/operations/upgrading.md#the-c-script-block-is-a-plugin", PermissionCodes.IntegrationsManage, box: PluginsBox),
            Kind("workflow.called_run_policy", "Workflow not started: a called workflow has its own run policy", [], IssueSeverity.Warning, AlertLifecycle.Condition, "Workflows calling a workflow with its own execution timeout or retry policy: {n} ({names}); they do not start, nor do workflows that call them. Remove the timeout and the retry policy from the called workflow, or set them on the call node.", "/app/workflows", "docs/operations/upgrading.md#workflows-that-call-a-workflow-with-its-own-run-policy", PermissionCodes.AutomationsManage, box: AutomationsBox),
            Kind("automation.resumed", "Automation runs again", [AutomationIdParameter], IssueSeverity.Info, AlertLifecycle.Event, "Automation '{name}' runs again: what stopped it is gone.", AutomationRoute, null, PermissionCodes.AutomationsManage, box: AutomationsBox, subjectAccessParameter: AutomationIdParameter),
            Kind("automation.trigger_unarmed", "Automation triggers can never fire", [AutomationIdParameter], IssueSeverity.Warning, AlertLifecycle.Condition, "Automation '{name}': triggers that can never fire: {n} ({reasons}).", AutomationRoute, "docs/operations/troubleshooting.md#automations-scenes-and-blueprints", PermissionCodes.AutomationsManage, box: AutomationsBox, subjectAccessParameter: AutomationIdParameter),
            Kind("automation.schedule_missed", "Scheduled automation did not run", [AutomationIdParameter], IssueSeverity.Warning, AlertLifecycle.Event, "Automation '{name}' did not run at {time}: Reeve was not available.", AutomationRoute, "docs/operations/troubleshooting.md#automations-scenes-and-blueprints", PermissionCodes.AutomationsManage, box: AutomationsBox, subjectAccessParameter: AutomationIdParameter),
            Kind("home.location_missing", "Sun triggers wait for the home location", [], IssueSeverity.Warning, AlertLifecycle.Condition, "Automations with a sun trigger: {n}; their sun triggers never fire while the home has no location.", "/app/admin/home", "docs/operations/troubleshooting.md#automations-scenes-and-blueprints", PermissionCodes.AutomationsManage, box: AutomationsBox),
            Kind("automation.references_missing", "Automation refers to something removed", [AutomationIdParameter], IssueSeverity.Warning, AlertLifecycle.Condition, "Automation '{name}': places naming something that was removed: {n}; a trigger among them never fires, and a run that needs one fails.", AutomationRoute, RemovedDevicesDocs, PermissionCodes.AutomationsManage, box: AutomationsBox, subjectAccessParameter: AutomationIdParameter),
            Kind("scene.references_missing", "Scene refers to removed devices", ["sceneId"], IssueSeverity.Warning, AlertLifecycle.Condition, "Scene '{name}': actions on removed devices: {n}; activation skips them.", "/app/scenes?edit={sceneId}", RemovedDevicesDocs, PermissionCodes.ScenesManage, box: AutomationsBox, subjectAccessParameter: "sceneId"),
            Kind("dashboard.references_missing", "Dashboard shows removed devices", ["dashboardId"], IssueSeverity.Warning, AlertLifecycle.Condition, "Shared dashboard '{name}': widgets on removed devices or helpers: {n}.", "/app/dashboard", RemovedDevicesDocs, PermissionCodes.DashboardsManage, box: AutomationsBox),
            Kind("helper.reference_unresolved", "Helper cannot find what it reads", ["helperId"], IssueSeverity.Warning, AlertLifecycle.Condition,
                "Helper '{name}' is not updated: {references}.", "/app/settings/helpers", "docs/reference/helpers.md#references-that-cannot-be-found",
                PermissionCodes.HelpersManage, box: AutomationsBox),
            Kind("device.dependencies_broken", "Device dependencies broken", [DeviceIdParameter], IssueSeverity.Error, AlertLifecycle.Condition, "{n} objects refer to features '{device}' no longer has.", DeviceRoute, "docs/operations/troubleshooting.md#device-model-changes", PermissionCodes.DevicesManage, box: DevicesBox, subjectAccessParameter: DeviceIdParameter,
                retiredMessage: "'{device}' was replaced by '{replacement}'; {n} objects still refer to it."),
            Kind("device.safety_sensor_unreachable", "Safety sensor unreachable", [DeviceIdParameter], IssueSeverity.Error, AlertLifecycle.Condition,
                "'{device}'{room} is unreachable, so it cannot warn you about {danger}.",
                DeviceRoute, "docs/operations/troubleshooting.md#devices", PermissionCodes.DevicesManage, box: DevicesBox, subjectAccessParameter: DeviceIdParameter),
            Kind("device.kept_for_meters", "Removed device kept for utility meters", [DeviceIdParameter], IssueSeverity.Warning, AlertLifecycle.Condition,
                "'{device}' was removed by its plugin and is kept, unavailable, because utility meters read from it: {meters}.",
                DeviceRoute, RemovedDevicesDocs, PermissionCodes.DevicesManage, box: DevicesBox, subjectAccessParameter: DeviceIdParameter),
            Kind("device.exposure_changed", "Matter endpoints changed", [DeviceIdParameter], IssueSeverity.Warning, AlertLifecycle.Event,
                "'{device}' changed {n} Matter endpoints ({summary}); Home-app automations on them may stop working.",
                DeviceRoute, "docs/operations/troubleshooting.md#device-model-changes", PermissionCodes.DevicesManage, box: DevicesBox, subjectAccessParameter: DeviceIdParameter,
                relocationSuffix: " Re-add this device in Google Home or Apple Home; room, name and routines are not carried over."),
            Kind("device.rehomed", "Device moved to a new device", [DeviceIdParameter, "targetDeviceId"], IssueSeverity.Warning, AlertLifecycle.Event,
                "'{device}' reported a different device type and moved to '{replacement}'. Its telemetry history, channel labels and critical keys are not carried over.",
                "/app/devices/{targetDeviceId}", "docs/operations/troubleshooting.md#device-model-changes", PermissionCodes.DevicesManage, box: DevicesBox, subjectAccessParameter: DeviceIdParameter,
                retiredMessage: "'{device}' reported a different device type and moved to '{replacement}'. Its telemetry history, channel labels and critical keys are not carried over. Its utility meters and dashboard tiles still point at '{device}'.")
        ];
        return kinds.ToDictionary(kind => kind.Code, StringComparer.Ordinal);
    }
}
