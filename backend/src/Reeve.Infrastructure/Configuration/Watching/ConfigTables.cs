using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Application.Generations;
using Reeve.Domain.Applications;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Notifications;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Workloads.Abstractions.Domain.Entities;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Configuration.Watching;

internal static class ConfigTables
{
    public sealed record Watched(Type Entity, ConfigGroup Group, string[] Properties);

    private static readonly Watched[] Rules =
    [
        Of<PluginInstallation>(ConfigGroup.Plugins, e => e.RepositoryId, e => e.PluginTypeId, e => e.InstalledVersion, e => e.ArtifactSha256,
            e => e.ArtifactManifestJson, e => e.SignatureStatus),
        Of<PluginInstance>(ConfigGroup.Plugins, e => e.PluginTypeId, e => e.IsEnabled, e => e.ConfigRevision, e => e.DisplayName),
        Of<PluginGrant>(
            ConfigGroup.Plugins, e => e.RepositoryId, e => e.PluginTypeId, e => e.GrantedCodesCsv, e => e.GrantedDeviceTypesCsv,
            e => e.GrantedHostsCsv, e => e.InstalledVersion),
        Of<PluginPool>(ConfigGroup.Plugins, e => e.TokenHash),
        Of<PluginPoolAssignment>(ConfigGroup.Plugins, e => e.PluginTypeId, e => e.PoolId),

        Of<LogicalDevice>(
            ConfigGroup.Devices, e => e.FriendlyName, e => e.DeviceType, e => e.RetiredAtUtc, e => e.FailoverPolicy,
            e => e.CriticalCapabilityKeysJson, e => e.FreshnessTtlSecondsOverride, e => e.RoomId, e => e.ExcludeFromAverageTemperature,
            e => e.BasicTilePreferences!, e => e.ReplacedByDeviceId),
        Of<Room>(ConfigGroup.Devices, e => e.Name),
        Of<DeviceSource>(
            ConfigGroup.Devices, e => e.LogicalDeviceId, e => e.PluginInstanceId, e => e.ExternalId, e => e.Priority, e => e.DeviceType),

        Of<User>(ConfigGroup.Access, e => e.Status, e => e.DisplayName, e => e.UserName),
        Of<Role>(ConfigGroup.Access),
        Of<Permission>(ConfigGroup.Access, e => e.Code),
        Of<RolePermission>(ConfigGroup.Access, e => e.RoleId, e => e.PermissionId),
        Of<UserRole>(ConfigGroup.Access, e => e.UserId, e => e.RoleId),
        Of<DeviceAccessOverride>(ConfigGroup.Access, e => e.UserId, e => e.LogicalDeviceId, e => e.Mode),
        Of<DeviceAccessTimeWindow>(
            ConfigGroup.Access, e => e.UserId, e => e.LogicalDeviceId, e => e.DayOfWeek, e => e.StartTime, e => e.EndTime),
        Of<SceneAccessOverride>(ConfigGroup.Access, e => e.UserId, e => e.SceneId, e => e.Mode),
        Of<SceneAccessTimeWindow>(ConfigGroup.Access, e => e.UserId, e => e.SceneId, e => e.DayOfWeek, e => e.StartTime, e => e.EndTime),
        Of<UserPresenceDevice>(
            ConfigGroup.Access, e => e.LogicalDeviceId, e => e.UserId, e => e.DeviceKind, e => e.ReporterLabel),

        Of<Helper>(
            ConfigGroup.Helpers, e => e.Name, e => e.AttachedToLogicalDeviceId, e => e.ExpressionBody,
            e => e.EvaluationDebounceMs, e => e.Type, e => e.ResultType, e => e.ConfigJson),
        Of<HelperExpressionDependency>(ConfigGroup.Helpers, e => e.HelperId, e => e.DependencyKey),

        Of<Automation>(
            ConfigGroup.Automations, e => e.Name, e => e.IsEnabled, e => e.WorkflowId, e => e.InputParametersJson, e => e.IsDebugMode,
            e => e.CreatedByUserId, e => e.TriggerMatchMode),
        Of<AutomationTrigger>(
            ConfigGroup.Automations, e => e.AutomationId, e => e.TriggerTypeId, e => e.ConfigurationJson, e => e.IsEnabled),
        Of<AutomationHold>(ConfigGroup.Automations),

        Of<IntegrationSetting>(ConfigGroup.Matter, e => e.ValueJson),
        Of<DeviceCloudExposure>(ConfigGroup.Matter, e => e.LogicalDeviceId, e => e.MetadataJson),
        Of<SceneBridgeExposure>(ConfigGroup.Matter, e => e.IsExposed),
        Of<Scene>(ConfigGroup.Matter, e => e.Name, e => e.IsEnabled),
        Of<DeviceAreaLabel>(ConfigGroup.Matter, e => e.AreaId, e => e.Label),
        Of<DeviceSource>(ConfigGroup.Matter, e => e.LogicalDeviceId),
        Of<LogicalDevice>(ConfigGroup.Matter, e => e.RoomId),
        Of<Room>(ConfigGroup.Matter, e => e.Name),
        Of<DeviceCurrentState>(ConfigGroup.Matter, e => e.CapabilityDescriptorJson),

        Of<EgressAllowlistEntry>(ConfigGroup.Egress, e => e.Kind, e => e.Pattern, e => e.Enabled),
        Of<UtilityMeter>(ConfigGroup.UtilityMeters, e => e.SourceDeviceId, e => e.SourceProperty, e => e.Unit, e => e.MeasurementKind),
        Of<Home>(
            ConfigGroup.Home, e => e.Name, e => e.Latitude, e => e.Longitude, e => e.RadiusMeters, e => e.TimeZoneId, e => e.Locale,
            e => e.Currency),
        Of<Geofence>(ConfigGroup.Geofences, e => e.Latitude, e => e.Longitude, e => e.RadiusMeters),
        Of<ResourceIndex>(
            ConfigGroup.Indexes, e => e.Name, e => e.Url, e => e.Branch, e => e.Priority, e => e.Enabled, e => e.CredentialId),
        Of<IntegrationSetting>(ConfigGroup.SignIn, e => e.ValueJson),
        Of<ObjectStorageProviderEntity>(ConfigGroup.ObjectStorage, e => e.Name, e => e.Kind, e => e.Settings, e => e.SecretCiphertext),
        Of<IntegrationSetting>(ConfigGroup.MediaPlane, e => e.ValueJson),
        Of<WorkloadSettingsRow>(ConfigGroup.Workloads, e => e.Document),
        Of<RuntimeSettingsEntity>(ConfigGroup.Workloads, e => e.Value),
        Of<Workflow>(
            ConfigGroup.Workflows, e => e.Name, e => e.CreatedByUserId, e => e.CurrentVersionId, e => e.ImportWarningsJson,
            e => e.ExecutionTimeoutSeconds, e => e.RetryPolicyJson, e => e.Mode, e => e.MaxConcurrentRuns, e => e.MaxQueuedRuns,
            e => e.OverflowBehavior),
        Of<WorkflowEnabledState>(ConfigGroup.Workflows, e => e.IsEnabled),

        Of<AlertRow>(ConfigGroup.Alerts, e => e.State, e => e.Active, e => e.MetadataJson, e => e.Message),
        Of<AlertSuppressionRow>(ConfigGroup.Alerts, e => e.Mode, e => e.UntilUtc),
        Of<PluginInstance>(ConfigGroup.Alerts),

        Of<WorkloadApplication>(ConfigGroup.Deployments, e => e.TypeId, e => e.IsEnabled, e => e.CreatedAtUtc),
        Of<PluginPool>(ConfigGroup.Deployments, e => e.ApplicationId, e => e.RequiredProcesses, e => e.Replicas),
        Of<WorkloadInstance>(
            ConfigGroup.Deployments, e => e.GroupInstanceId, e => e.GroupId, e => e.WorkloadId, e => e.State, e => e.StateMessage,
            e => e.Provider, e => e.LastTransitionAtUtc),
        Of<WorkloadGroup>(ConfigGroup.Deployments, e => e.GroupId, e => e.SourceKey, e => e.InstalledVersion),
        Of<RetainedVolume>(
            ConfigGroup.Deployments, e => e.ClaimedByWorkloadInstanceId, e => e.ReattachedAtUtc, e => e.PurgedAtUtc,
            e => e.ResourceName, e => e.VolumeId),

        Of<AlertDeliveryOutboxRow>(ConfigGroup.Deliveries, e => e.State),
        Of<AlertRow>(ConfigGroup.Deliveries),
        Of<PluginInstance>(ConfigGroup.Deliveries),
        Of<UserNotificationRow>(ConfigGroup.Deliveries),
        Of<User>(ConfigGroup.Deliveries),

        Of<PluginOperation>(ConfigGroup.Upkeep, e => e.FinishedUtc),
        Of<PluginGrant>(ConfigGroup.Upkeep, e => e.UpdateRestorePointJson),
        Of<WorkloadUpdateIntent>(ConfigGroup.Upkeep, e => e.CompletedAtUtc),
        Of<OnboardingSession>(ConfigGroup.Upkeep, e => e.Status),
        Of<TrustedSigningKey>(
            ConfigGroup.Upkeep, e => e.PublicKeyMlDsa65, e => e.SignedByIdentifier, e => e.Note, e => e.TrustedAtUtc,
            e => e.RevokedAtUtc),

        Of<Workflow>(ConfigGroup.References, e => e.Name, e => e.CurrentVersionId, e => e.ExecutionTimeoutSeconds, e => e.RetryPolicyJson),
        Of<Scene>(ConfigGroup.References, e => e.Name),
        Of<SceneDeviceAction>(ConfigGroup.References, e => e.SceneId, e => e.LogicalDeviceId),
        Of<SharedDashboard>(ConfigGroup.References, e => e.Name, e => e.DefinitionJson),
        Of<Automation>(ConfigGroup.References, e => e.Name, e => e.IsEnabled),
        Of<AutomationHold>(ConfigGroup.References),
        Of<DeviceModelFinding>(ConfigGroup.References, e => e.ClearedAtUtc, e => e.Severity),

        Of<BabyMonitorProfile>(ConfigGroup.BabyMonitor, e => e.Version, e => e.CameraDeviceId),
        Of<BabyMonitorProfileMember>(ConfigGroup.BabyMonitor),
        Of<LogicalDevice>(ConfigGroup.BabyMonitor, e => e.RetiredAtUtc),
        Of<User>(ConfigGroup.BabyMonitor, e => e.Status, e => e.DisplayName),
    ];

    private static readonly ILookup<Type, Watched> ByEntity = Rules.ToLookup(watched => watched.Entity);

    private static readonly ConditionalWeakTable<IEntityType, IReadOnlySet<ConfigGroup>> Deletions = [];

    public static IReadOnlyList<Watched> Entities => Rules;

    public static IEnumerable<ConfigGroup> GroupsOf(EntityEntry entry) => entry.State switch
    {
        EntityState.Added => OfRow(entry.Metadata),
        EntityState.Deleted => OfDelete(entry.Metadata),
        EntityState.Modified => OfChange(entry.Metadata, property => entry.Property(property).IsModified),
        _ => [],
    };

    public static IEnumerable<ConfigGroup> OfRow(IEntityType entity) => ByEntity[entity.ClrType].Select(watched => watched.Group);

    public static IEnumerable<ConfigGroup> OfUpdate(IEntityType entity, IReadOnlySet<string> properties) =>
        OfChange(entity, properties.Contains);

    public static IReadOnlySet<ConfigGroup> OfDelete(IEntityType entity) => Deletions.GetValue(entity, static deleted => Reached(deleted));

    private static IEnumerable<ConfigGroup> OfChange(IEntityType entity, Func<string, bool> changed) =>
        ByEntity[entity.ClrType].Where(watched => watched.Properties.Any(changed)).Select(watched => watched.Group);

    private static HashSet<ConfigGroup> Reached(IEntityType deleted)
    {
        var groups = OfRow(deleted).ToHashSet();
        var visited = new HashSet<IEntityType> { deleted };
        var parents = new Queue<IEntityType>([deleted]);
        while (parents.TryDequeue(out var parent))
        {
            foreach (var key in parent.GetReferencingForeignKeys())
            {
                var dependent = key.DeclaringEntityType;
                switch (key.DeleteBehavior)
                {
                    case DeleteBehavior.Cascade:
                        groups.UnionWith(OfRow(dependent));
                        if (visited.Add(dependent))
                        {
                            parents.Enqueue(dependent);
                        }

                        break;
                    case DeleteBehavior.SetNull:
                        groups.UnionWith(OfChange(dependent, property => key.Properties.Any(column => column.Name == property)));
                        break;
                }
            }
        }

        return groups;
    }

    private static Watched Of<TEntity>(ConfigGroup group, params Expression<Func<TEntity, object?>>[] properties)
        where TEntity : class =>
        new(typeof(TEntity), group, [.. properties.Select(NameOf)]);

    private static string NameOf<TEntity>(Expression<Func<TEntity, object?>> property) =>
        ((MemberExpression)(property.Body is UnaryExpression boxed ? boxed.Operand : property.Body)).Member.Name;
}
