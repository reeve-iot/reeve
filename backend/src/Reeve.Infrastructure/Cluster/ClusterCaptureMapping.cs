using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Cluster;

public static class ClusterCaptureMapping
{
    private const string AccessCaptureGroup = "access";

    public static void Declare(IClusterMappingBuilder map)
    {
        ArgumentNullException.ThrowIfNull(map);

        map.Entity<Role>(AccessCaptureGroup).NoKey().AllColumns();
        map.Entity<RolePermission>(AccessCaptureGroup).NoKey().AllColumns();
        map.Entity<UserRole>(AccessCaptureGroup).Key(e => e.UserId.ToString()).AllColumns();
        map.Entity<User>(AccessCaptureGroup).Key(e => e.Id.ToString()).Columns(e => e.Status, e => e.IsBuiltInAdministrator);
        map.Entity<PersonalAccessToken>(AccessCaptureGroup).Key(e => e.UserId.ToString())
            .Columns(e => e.ScopesJson, e => e.ExpiresAtUtc, e => e.RevokedAtUtc);
        map.Entity<DeviceAccessOverride>(AccessCaptureGroup).Key(e => e.UserId.ToString()).AllColumns();
        map.Entity<DeviceAccessTimeWindow>(AccessCaptureGroup).Key(e => e.UserId.ToString()).AllColumns();
        map.Entity<SceneAccessOverride>(AccessCaptureGroup).Key(e => e.UserId.ToString()).AllColumns();
        map.Entity<SceneAccessTimeWindow>(AccessCaptureGroup).Key(e => e.UserId.ToString()).AllColumns();
        map.Entity<Home>(AccessCaptureGroup).NoKey().Columns(e => e.TimeZoneId);
        map.Entity<UserPresenceDevice>(AccessCaptureGroup).Key(e => e.UserId.ToString()).AllColumns();

        map.Entity<PluginInstallation>("plugin_type").Key(e => e.PluginTypeId.ToLowerInvariant())
            .Columns(e => e.RepositoryId, e => e.PluginTypeId, e => e.InstalledVersion, e => e.ArtifactSha256, e => e.ArtifactManifestJson,
                e => e.SignatureStatus);
        map.Entity<PluginUninstallTombstone>("plugin_type").Key(e => e.TypeId.ToLowerInvariant()).AllColumns();
        map.Entity<PluginInstance>("plugin_instance").Key(e => e.Id.ToString()).Columns(e => e.PluginTypeId, e => e.IsEnabled);
        map.Entity<PluginGrant>("plugin_grant").Key(e => e.PluginTypeId.ToLowerInvariant()).Columns(
            e => e.RepositoryId, e => e.PluginTypeId, e => e.GrantedCodesCsv, e => e.GrantedDeviceTypesCsv, e => e.GrantedHostsCsv,
            e => e.InstalledVersion, e => e.ConsentedProfile);
        map.Entity<PluginPool>("plugin_pool").Key(e => e.Id).Columns(e => e.Id, e => e.TokenHash);
        map.Entity<PluginPoolAssignment>("plugin_pool_assignment").Key(e => e.PluginTypeId.ToLowerInvariant())
            .Columns(e => e.PluginTypeId, e => e.PoolId);

        map.Entity<LogicalDevice>("device").Key(e => e.Id.ToString()).Columns(
            e => e.FriendlyName, e => e.IsFriendlyNameUserSet, e => e.RoomId, e => e.FailoverPolicy, e => e.CriticalCapabilityKeysJson,
            e => e.FreshnessTtlSecondsOverride, e => e.DeviceType, e => e.RetiredAtUtc, e => e.ReplacedByDeviceId, e => e.RehomedSourceId);
        map.Entity<DeviceSource>("device").Key(e => e.LogicalDeviceId?.ToString() ?? string.Empty).Columns(
            e => e.LogicalDeviceId, e => e.FriendlyName, e => e.Priority, e => e.PluginInstanceId, e => e.ExternalId);

        map.Entity<Helper>("helper").Key(e => e.Id.ToString()).Columns(
            e => e.Type, e => e.Name, e => e.DisplayName, e => e.ConfigJson, e => e.AttachedToLogicalDeviceId, e => e.ExpressionBody,
            e => e.ResultType, e => e.EvaluationDebounceMs);
        map.Entity<HelperExpressionDependency>("helper").Key(e => e.HelperId.ToString()).AllColumns();

        map.Entity<Automation>("automation").Key(e => e.Id.ToString()).Columns(
            e => e.Name, e => e.IsEnabled, e => e.IsDebugMode, e => e.TriggerMatchMode, e => e.WorkflowId, e => e.InputParametersJson);
        map.Entity<AutomationTrigger>("automation").Key(e => e.AutomationId.ToString()).Columns(
            e => e.AutomationId, e => e.TriggerTypeId, e => e.ConfigurationJson, e => e.IsEnabled);

        map.Entity<WorkflowEnabledState>("workflow").Key(e => e.WorkflowId.ToString()).AllColumns();
        map.Entity<ReeveWorkflow.Core.Model.Workflow>("workflow").Key(e => e.Id.ToString()).Columns(e => e.CurrentVersionId);
        map.Entity<UtilityMeter>("utility_meter").Key(e => e.Id.ToString())
            .Columns(e => e.SourceDeviceId, e => e.SourceProperty, e => e.MeasurementKind);
        map.Entity<Scene>("matter_bridge").Key(e => e.Id.ToString()).Columns(e => e.Name, e => e.IsEnabled);
        map.Entity<DeviceAreaLabel>("matter_bridge").Key(e => e.LogicalDeviceId.ToString()).Columns(e => e.AreaId, e => e.Label);
        map.Entity<EgressAllowlistEntry>("egress").NoKey().AllColumns();
        map.Entity<ObjectStorageProviderEntity>("object-storage").NoKey().AllColumns();
        map.Entity<ResourceIndex>("indexes").NoKey().Columns(
            e => e.Name, e => e.Url, e => e.Branch, e => e.Priority, e => e.CredentialId, e => e.Enabled);
    }
}

public static class ClusterCaptureRegistration
{
    public static IServiceCollection AddReeveClusterCapture(this IServiceCollection services) =>
        services.AddReeveClusterEntityFrameworkCore(ClusterCaptureMapping.Declare);
}
