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
            Kind("plugin.issue", "Plugin issue", ["pluginInstanceId", "code", "subject"], null, AlertLifecycle.Condition, "{message}", "/app/admin/plugins/{pluginInstanceId}/diagnostics", "docs/reference/repairs.md", PermissionCodes.IntegrationsManage, optionalParameters: ["subject"], box: "plugins"),
            Kind("plugin.secret_unreadable", "Plugin secret unreadable", ["pluginInstanceId"], IssueSeverity.Error, AlertLifecycle.Condition, "'{instance}' cannot start: a secret reference does not resolve.", "/app/admin/integrations/secrets", "docs/architecture/security/secrets-and-audit.md", PermissionCodes.IntegrationsManage, PermissionCodes.SecretsBind, box: "plugins"),
            Kind("plugin.load_fault", "Plugin failed to start", ["pluginInstanceId"], IssueSeverity.Error, AlertLifecycle.Condition, "'{instance}' failed to start on {replicas}: {reason}.", "/app/admin/plugins/{pluginInstanceId}/diagnostics", null, PermissionCodes.IntegrationsManage, box: "plugins"),
            Kind("plugin.pool_not_connected", "Plugin pool not connected", ["poolId"], IssueSeverity.Error, AlertLifecycle.Condition, "The pool '{pool}' is not connected: {since}. {waiting} plugin instances wait for it.", "/app/admin/plugin-pools", null, PermissionCodes.IntegrationsManage, box: "plugins"),
            Kind("plugin.roll_incomplete", "Plugin update incomplete", ["pluginInstanceId", "workload"], null, AlertLifecycle.Condition, "{rollMessage}", "/app/system/plugins", "docs/operations/upgrading.md", PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove, box: "roll"),
            Kind("workload.diagnostic", "Workload diagnostic", ["pluginInstanceId", "code"], null, AlertLifecycle.Condition, "{message}", "/app/admin/plugins/{pluginInstanceId}/deployment", null, PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove, box: "workloads"),
            Kind("workload.rollback_failed", "Workload rollback failed", ["pluginInstanceId", "code"], null, AlertLifecycle.Condition, "{message}", "/app/admin/plugins/{pluginInstanceId}/deployment", null, PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove, box: "roll"),
            Kind("workload.volumes_awaiting_decision", "Workload volumes awaiting a decision", ["volumeId"], IssueSeverity.Warning, AlertLifecycle.Condition, "Retained volume '{name}' is detached and awaits a decision.", "/app/admin/integrations/workload-orchestrator", null, PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove, box: "workloads"),
            Kind("egress.denied", "Egress connection refused", ["subsystem", "pluginInstanceId", "host", "port"], IssueSeverity.Error, AlertLifecycle.Event, "{subject} was refused a connection to {host}:{port}: {reason}.", "/app/admin/egress", null, PermissionCodes.EgressView, PermissionCodes.EgressManage, box: "egress", optionalParameters: ["pluginInstanceId"], highRate: true),
            Kind("tls.certificate_rejected", "TLS certificate rejected", ["subsystem", "host", "issuer"], IssueSeverity.Error, AlertLifecycle.Event, "{subsystem} refused the certificate of {host} issued by '{issuer}': {reason}.", null, "docs/operations/configuration.md", PermissionCodes.HomeManage, box: "certificates", highRate: true),
            Kind("secrets.provider_unhealthy", "Secret provider unhealthy", ["providerId"], IssueSeverity.Error, AlertLifecycle.Condition, "Secret provider '{id}' is unhealthy on {replicas}: {reason}.", "/app/admin/integrations/secrets", null, PermissionCodes.SecretsBind, box: "secrets"),
            Kind("secrets.references_unresolved", "Secret references unresolved", [], IssueSeverity.Warning, AlertLifecycle.Condition, "{n} secret references do not resolve.", "/app/admin/integrations/secrets?tab=stored", null, PermissionCodes.SecretsBind, box: "secrets"),
            Kind("cluster.safe_mode", "Replica in safe mode", ["replica"], IssueSeverity.Critical, AlertLifecycle.Condition, "Replica {replica} is in safe mode: {reason}.", "/app/system/cluster", null, PermissionCodes.HomeManage, box: "cluster"),
            Kind("cluster.replica_id_conflict", "Replica id conflict", ["replicaId"], IssueSeverity.Error, AlertLifecycle.Condition, "Two processes are using REPLICA_ID={replicaId}. Each replica needs a unique id.", "/app/system/cluster", null, PermissionCodes.HomeManage, box: "cluster"),
            Kind("cluster.boot_failing", "Replica failing to boot", ["replica"], IssueSeverity.Error, AlertLifecycle.Condition, "Replica {replica} failed to boot {n} times: {reason}.", "/app/system/cluster", null, PermissionCodes.HomeManage, box: "cluster"),
            Kind("cluster.start_refused", "Replica refused to start", ["replica"], IssueSeverity.Warning, AlertLifecycle.Condition, "Replica {replica} was refused at start-up: {reason}.", "/app/system/cluster", "docs/operations/upgrading.md#the-full-stop", PermissionCodes.HomeManage, box: "cluster"),
            Kind("configuration.invalid", "Managed configuration refused", ["feature", "replica"], IssueSeverity.Error, AlertLifecycle.Condition, "The managed configuration of '{feature}' is invalid on replica {replica}: {reason}.", null, "docs/operations/managed-configuration.md", PermissionCodes.HomeManage, box: "cluster"),
            Kind("configuration.pending", "Declared configuration not applied", ["feature", "replica"], IssueSeverity.Warning, AlertLifecycle.Condition, "The declared configuration of '{feature}' is not applied: {reason}.", null, "docs/operations/managed-configuration.md#applied-snapshots", PermissionCodes.HomeManage, box: "cluster", optionalParameters: ["replica"]),
            Kind("automation.disabled", "Automation disabled", ["automationId"], IssueSeverity.Error, AlertLifecycle.Condition, "Automation '{name}' was disabled: {reason}.", "/app/automations/{automationId}", null, PermissionCodes.AutomationsManage, box: "automations", subjectAccessParameter: "automationId"),
            Kind("workflow.scripting_switched_off", "Workflow not started: scripting is off", ["workflowId"], IssueSeverity.Warning, AlertLifecycle.Event, "Workflow '{name}' was not started: it holds a C# script block, or calls a workflow that does, and the deployment turned C# scripting off ({setting} is false). It stays stored and is not changed.", "/app/workflows?edit={workflowId}", "docs/operations/managed-configuration.md#turning-the-script-block-off", PermissionCodes.AutomationsManage, box: "automations", subjectAccessParameter: "workflowId"),
            Kind("automation.resumed", "Automation re-enabled", ["automationId"], IssueSeverity.Info, AlertLifecycle.Event, "Automation '{name}' was re-enabled: the devices it uses declare its targets again.", "/app/automations/{automationId}", null, PermissionCodes.AutomationsManage, box: "automations", subjectAccessParameter: "automationId"),
            Kind("automation.trigger_unarmed", "Automation triggers cannot be armed", ["automationId"], IssueSeverity.Warning, AlertLifecycle.Condition, "Automation '{name}': triggers that cannot be armed: {n} ({reasons}); they never fire.", "/app/automations/{automationId}", "docs/operations/troubleshooting.md#automations-scenes-and-blueprints", PermissionCodes.AutomationsManage, box: "automations", subjectAccessParameter: "automationId"),
            Kind("home.location_missing", "Sun triggers wait for the home location", [], IssueSeverity.Warning, AlertLifecycle.Condition, "Automations with a sun trigger: {n}; their sun triggers never fire while the home has no location.", "/app/admin/home", "docs/operations/troubleshooting.md#automations-scenes-and-blueprints", PermissionCodes.AutomationsManage, box: "automations"),
            Kind("automation.references_missing", "Automation refers to removed devices", ["automationId"], IssueSeverity.Warning, AlertLifecycle.Condition, "Automation '{name}': places naming removed devices or helpers: {n}; the runs that need them fail.", "/app/automations/{automationId}", "docs/operations/troubleshooting.md#removed-devices", PermissionCodes.AutomationsManage, box: "automations", subjectAccessParameter: "automationId"),
            Kind("scene.references_missing", "Scene refers to removed devices", ["sceneId"], IssueSeverity.Warning, AlertLifecycle.Condition, "Scene '{name}': actions on removed devices: {n}; activation skips them.", "/app/scenes?edit={sceneId}", "docs/operations/troubleshooting.md#removed-devices", PermissionCodes.ScenesManage, box: "automations", subjectAccessParameter: "sceneId"),
            Kind("dashboard.references_missing", "Dashboard shows removed devices", ["dashboardId"], IssueSeverity.Warning, AlertLifecycle.Condition, "Shared dashboard '{name}': widgets on removed devices or helpers: {n}.", "/app/dashboard", "docs/operations/troubleshooting.md#removed-devices", PermissionCodes.DashboardsManage, box: "automations"),
            Kind("device.dependencies_broken", "Device dependencies broken", ["deviceId"], IssueSeverity.Error, AlertLifecycle.Condition, "{n} objects refer to features '{device}' no longer has.", "/app/devices/{deviceId}", "docs/operations/troubleshooting.md#device-model-changes", PermissionCodes.DevicesManage, box: "devices", subjectAccessParameter: "deviceId",
                retiredMessage: "'{device}' was replaced by '{replacement}'; {n} objects still refer to it."),
            Kind("device.kept_for_meters", "Removed device kept for utility meters", ["deviceId"], IssueSeverity.Warning, AlertLifecycle.Condition,
                "'{device}' was removed by its plugin and is kept, unavailable, because utility meters read from it: {meters}.",
                "/app/devices/{deviceId}", "docs/operations/troubleshooting.md#removed-devices", PermissionCodes.DevicesManage, box: "devices", subjectAccessParameter: "deviceId"),
            Kind("device.exposure_changed", "Matter endpoints changed", ["deviceId"], IssueSeverity.Warning, AlertLifecycle.Event,
                "'{device}' changed {n} Matter endpoints ({summary}); Home-app automations on them may stop working.",
                "/app/devices/{deviceId}", "docs/operations/troubleshooting.md#device-model-changes", PermissionCodes.DevicesManage, box: "devices", subjectAccessParameter: "deviceId",
                relocationSuffix: " Re-add this device in Google Home or Apple Home; room, name and routines are not carried over."),
            Kind("device.rehomed", "Device moved to a new device", ["deviceId", "targetDeviceId"], IssueSeverity.Warning, AlertLifecycle.Event,
                "'{device}' reported a different device type and moved to '{replacement}'. Its telemetry history, channel labels and critical keys are not carried over.",
                "/app/devices/{targetDeviceId}", "docs/operations/troubleshooting.md#device-model-changes", PermissionCodes.DevicesManage, box: "devices", subjectAccessParameter: "deviceId",
                retiredMessage: "'{device}' reported a different device type and moved to '{replacement}'. Its telemetry history, channel labels and critical keys are not carried over. Its utility meters and dashboard tiles still point at '{device}'.")
        ];
        return kinds.ToDictionary(kind => kind.Code, StringComparer.Ordinal);
    }
}
