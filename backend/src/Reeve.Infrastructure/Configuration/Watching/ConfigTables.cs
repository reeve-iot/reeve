using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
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

internal sealed partial class ConfigTables
{
    private sealed record Watched(Type Entity, ConfigGroup Group, string[] Properties);

    private sealed record WatchedTable(ConfigGroup Group, Regex? Columns);

    private static readonly Watched[] Entities =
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
        Of<UtilityMeter>(ConfigGroup.UtilityMeters, e => e.SourceDeviceId, e => e.SourceProperty, e => e.MeasurementKind),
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

    private static readonly ILookup<Type, Watched> ByEntity = Entities.ToLookup(watched => watched.Entity);

    private static readonly ConditionalWeakTable<IModel, ConfigTables> ByModel = [];

    private readonly ILookup<string, WatchedTable> tables;
    private readonly Regex writes;

    private ConfigTables(IModel model)
    {
        tables = Entities
            .Select(watched => (Watched: watched, Entity: model.FindEntityType(watched.Entity)))
            .Where(pair => pair.Entity is not null)
            .ToLookup(
                pair => pair.Entity!.GetSchemaQualifiedTableName()!,
                pair => new WatchedTable(pair.Watched.Group, ColumnsOf(pair.Entity!, pair.Watched.Properties)),
                StringComparer.OrdinalIgnoreCase);
        var names = string.Join('|', tables.Select(table => Regex.Escape(table.Key)));
        writes = new Regex(
            $@"\b(?<verb>update|delete\s+from|insert\s+into)\s+(?:only\s+)?(?<table>{names})\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            Regex.InfiniteMatchTimeout);
    }

    public static ConfigTables For(IModel model) => ByModel.GetValue(model, static key => new ConfigTables(key));

    public static IEnumerable<ConfigGroup> GroupsOf(EntityEntry entry) => entry.State switch
    {
        EntityState.Added or EntityState.Deleted => ByEntity[entry.Metadata.ClrType].Select(watched => watched.Group),
        EntityState.Modified => ByEntity[entry.Metadata.ClrType]
            .Where(watched => watched.Properties.Any(property => entry.Property(property).IsModified))
            .Select(watched => watched.Group),
        _ => [],
    };

    public IReadOnlySet<ConfigGroup> GroupsWrittenBy(string sql)
    {
        var groups = new HashSet<ConfigGroup>();
        var text = sql.Replace("\"", string.Empty, StringComparison.Ordinal);
        foreach (Match write in writes.Matches(text))
        {
            var updates = write.Groups["verb"].ValueSpan.Equals("update", StringComparison.OrdinalIgnoreCase);
            var named = (updates ? Assignments() : InsertedColumns()).Match(text, write.Index + write.Length);
            groups.UnionWith(tables[write.Groups["table"].Value]
                .Where(table => named.Success && table.Columns is { } columns ? columns.IsMatch(named.Value) : !updates)
                .Select(table => table.Group));
        }

        return groups;
    }

    private static Watched Of<TEntity>(ConfigGroup group, params Expression<Func<TEntity, object?>>[] properties)
        where TEntity : class =>
        new(typeof(TEntity), group, [.. properties.Select(NameOf)]);

    private static string NameOf<TEntity>(Expression<Func<TEntity, object?>> property) =>
        ((MemberExpression)(property.Body is UnaryExpression boxed ? boxed.Operand : property.Body)).Member.Name;

    private static Regex? ColumnsOf(IEntityType entity, string[] properties)
    {
        if (properties.Length == 0)
        {
            return null;
        }

        var columns = properties.Select(property => Regex.Escape(entity.FindProperty(property)!.GetColumnName()));
        return new Regex(
            $@"\b(?:{string.Join('|', columns)})\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            Regex.InfiniteMatchTimeout);
    }

    [GeneratedRegex(@"\bset\b.*?(?=\bwhere\b|\bfrom\b|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Assignments();

    [GeneratedRegex(@"\G\s*(?:as\s+\w+\s*)?\([^)]*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InsertedColumns();
}
