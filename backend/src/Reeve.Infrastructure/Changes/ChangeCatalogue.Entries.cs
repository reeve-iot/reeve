using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Reeve.Api.Contracts.Changes;
using Reeve.Application.Generations;
using Reeve.Domain.Applications;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Notifications;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Workloads.Abstractions.Domain.Entities;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Changes;

internal sealed partial class ChangeCatalogue
{
    private const string Telemetry = "telemetry";
    private const string Logs = "a log of what happened";
    private const string Sessions = "sessions, tokens and keys that no screen lists";
    private const string Caches = "a cache of something stored elsewhere";
    private const string Outbox = "an outbox that only its sender reads";
    private const string RunState = "the state of a run or a pass that only its owner reads";

    private static EntryOf<TEntity> For<TEntity>()
        where TEntity : class => new();

    private static CatalogueEntry NotPublic(string name, string reason) =>
        new(
            typeof(WorkflowDbContext).Assembly.GetType($"{typeof(WorkflowDbContext).Namespace}.{name}", throwOnError: true)!,
            [], [], reason);

    private static CatalogueEntry[] ProductEntries() =>
    [
        For<Home>()
            .Group(ConfigGroup.Home, e => e.Name, e => e.Latitude, e => e.Longitude, e => e.RadiusMeters, e => e.TimeZoneId, e => e.Locale,
                e => e.Currency)
            .Own(ChangeKind.Home),
        For<Room>()
            .Group(ConfigGroup.Devices, e => e.Name)
            .Group(ConfigGroup.Matter, e => e.Name)
            .Own(ChangeKind.Room),
        For<LogicalDevice>()
            .Group(
                ConfigGroup.Devices, e => e.FriendlyName, e => e.DeviceType, e => e.RetiredAtUtc, e => e.FailoverPolicy,
                e => e.CriticalCapabilityKeysJson, e => e.FreshnessTtlSecondsOverride, e => e.RoomId, e => e.ExcludeFromAverageTemperature,
                e => e.BasicTilePreferences, e => e.ReplacedByDeviceId)
            .Group(ConfigGroup.Matter, e => e.RoomId)
            .Group(ConfigGroup.BabyMonitor, e => e.RetiredAtUtc)
            .Own(ChangeKind.Device, e => e.UpdatedAtUtc)
            .WhenRemoved(ChangeKind.LiveDevice),
        For<DeviceSource>()
            .Group(
                ConfigGroup.Devices, e => e.LogicalDeviceId, e => e.PluginInstanceId, e => e.ExternalId, e => e.Priority, e => e.DeviceType)
            .Group(ConfigGroup.Matter, e => e.LogicalDeviceId)
            .Own(ChangeKind.DeviceSource, e => e.LastSeenAtUtc)
            .Owner(ChangeKind.Device, e => e.LogicalDeviceId, e => e.LastSeenAtUtc)
            .WhenLeft(ChangeKind.LiveDevice, e => e.LogicalDeviceId),
        For<DeviceCurrentState>()
            .Group(ConfigGroup.Matter, e => e.CapabilityDescriptorJson)
            .Own(
                ChangeKind.DeviceSource, e => e.DeviceSourceId, e => e.CapturedAtUtc, e => e.LastSeenAtUtc, e => e.RawPayloadJson,
                e => e.SourceObservedAtUtc, e => e.StateVersion, e => e.TypedStateJson),
        For<DeviceModelFinding>()
            .Group(ConfigGroup.References, e => e.ClearedAtUtc, e => e.Severity)
            .Owner(ChangeKind.DeviceFinding, e => e.DeviceId),
        For<DeviceCapability>().Owner(ChangeKind.Device, e => e.LogicalDeviceId),
        For<DeviceChannelLabel>().Owner(ChangeKind.Device, e => e.LogicalDeviceId),
        For<DeviceAreaLabel>()
            .Group(ConfigGroup.Matter, e => e.AreaId, e => e.Label)
            .Owner(ChangeKind.Device, e => e.LogicalDeviceId),
        For<DeviceCloudExposure>()
            .Group(ConfigGroup.Matter, e => e.LogicalDeviceId, e => e.MetadataJson)
            .Own(ChangeKind.MatterExposure, e => e.UpdatedAtUtc),
        For<MergeSuggestion>().Own(ChangeKind.MergeSuggestion),
        For<DiscoveredCandidate>().Own(ChangeKind.DiscoveredCandidate, e => e.LastSeenUtc, e => e.ExpiresAtUtc),
        For<NodeHardwareInventoryItem>().Unnamed(ChangeKind.Workload, e => e.LastSeenUtc),
        For<OnboardingSession>()
            .Group(ConfigGroup.Upkeep, e => e.Status)
            .Own(ChangeKind.Onboarding, e => e.LastActivityAtUtc, e => e.Version),

        For<Scene>()
            .Group(ConfigGroup.Matter, e => e.Name, e => e.IsEnabled)
            .Group(ConfigGroup.References, e => e.Name)
            .Own(ChangeKind.Scene, e => e.LastActivatedAtUtc),
        For<SceneDeviceAction>()
            .Group(ConfigGroup.References, e => e.SceneId, e => e.LogicalDeviceId)
            .Owner(ChangeKind.Scene, e => e.SceneId),
        For<SceneBridgeExposure>()
            .Group(ConfigGroup.Matter, e => e.IsExposed)
            .Owner(ChangeKind.Scene, e => e.SceneId),
        For<Helper>()
            .Group(
                ConfigGroup.Helpers, e => e.Name, e => e.AttachedToLogicalDeviceId, e => e.ExpressionBody,
                e => e.EvaluationDebounceMs, e => e.Type, e => e.ResultType, e => e.ConfigJson)
            .Own(
                ChangeKind.Helper, e => e.ValueJson, e => e.ValueVersion, e => e.UpdatedAtUtc, e => e.LastEvaluationStatus,
                e => e.LastEvaluationDetail, e => e.LastEvaluationStatusChangedAtUtc),
        For<HelperExpressionDependency>()
            .Group(ConfigGroup.Helpers, e => e.HelperId, e => e.DependencyKey)
            .Owner(ChangeKind.Helper, e => e.HelperId),
        For<SharedDashboard>()
            .Group(ConfigGroup.References, e => e.Name, e => e.DefinitionJson)
            .Own(ChangeKind.Dashboard),
        For<UserDashboard>().Own(ChangeKind.Dashboard),
        For<UserPinnedDashboard>().Owner(ChangeKind.Preferences, e => e.UserId),
        For<Domain.Entities.UserPreferences>().Own(ChangeKind.Preferences),

        For<Automation>()
            .Group(
                ConfigGroup.Automations, e => e.Name, e => e.IsEnabled, e => e.WorkflowId, e => e.InputParametersJson, e => e.IsDebugMode,
                e => e.CreatedByUserId, e => e.TriggerMatchMode)
            .Group(ConfigGroup.References, e => e.Name, e => e.IsEnabled)
            .Own(ChangeKind.Automation),
        For<AutomationTrigger>()
            .Group(ConfigGroup.Automations, e => e.AutomationId, e => e.TriggerTypeId, e => e.ConfigurationJson, e => e.IsEnabled)
            .Owner(ChangeKind.Automation, e => e.AutomationId),
        For<AutomationHold>()
            .Group(ConfigGroup.Automations)
            .Group(ConfigGroup.References)
            .Owner(ChangeKind.Automation, e => e.AutomationId),
        For<AutomationFolder>().Own(ChangeKind.AutomationFolder),
        For<TriggerMark>().Silent(RunState),
        For<Workflow>()
            .Group(
                ConfigGroup.Workflows, e => e.Name, e => e.CreatedByUserId, e => e.CurrentVersionId, e => e.ImportWarningsJson,
                e => e.ExecutionTimeoutSeconds, e => e.RetryPolicyJson, e => e.Mode, e => e.MaxConcurrentRuns, e => e.MaxQueuedRuns,
                e => e.OverflowBehavior)
            .Group(ConfigGroup.References, e => e.Name, e => e.CurrentVersionId, e => e.ExecutionTimeoutSeconds, e => e.RetryPolicyJson)
            .Own(ChangeKind.Workflow),
        For<WorkflowVersion>().Owner(ChangeKind.Workflow, e => e.WorkflowId),
        For<WorkflowEnabledState>()
            .Group(ConfigGroup.Workflows, e => e.IsEnabled)
            .Own(ChangeKind.Workflow),
        For<WorkflowCompilation>().Silent(Caches),
        For<WorkflowExecutionLog>().Silent(RunState),
        For<WorkflowExecutionLogEntry>().Silent(Logs),
        For<WorkflowExecutionStep>().Silent(RunState),
        NotPublic("MachineRunEntity", RunState),
        NotPublic("MachineRunWaitEntity", RunState),
        NotPublic("MachineRunBudgetEntity", RunState),
        For<WebhookInvocation>().Silent(Logs),

        For<Geofence>()
            .Group(ConfigGroup.Geofences, e => e.Latitude, e => e.Longitude, e => e.RadiusMeters)
            .Own(ChangeKind.Geofence),
        For<UserGeofenceSignal>().Silent(RunState),
        For<UserLocation>().Silent(Telemetry),
        For<UtilityMeter>()
            .Group(ConfigGroup.UtilityMeters, e => e.SourceDeviceId, e => e.SourceProperty, e => e.Unit, e => e.MeasurementKind)
            .Own(ChangeKind.Meter),
        For<MeterHour>().Silent(Telemetry),
        For<MeterLedger>().Silent(RunState),
        For<TariffPlan>().Own(ChangeKind.Tariff),
        For<TariffComponent>().Owner(ChangeKind.Tariff, e => e.TariffPlanId),
        For<TariffFormula>().Owner(ChangeKind.Tariff, e => e.TariffPlanId),
        For<TariffVariable>().Owner(ChangeKind.Tariff, e => e.TariffPlanId),
        For<ScheduledCoefficientRule>().Unnamed(ChangeKind.Tariff),

        For<User>()
            .Group(ConfigGroup.Access, e => e.Status, e => e.DisplayName, e => e.UserName)
            .Group(ConfigGroup.Deliveries)
            .Group(ConfigGroup.BabyMonitor, e => e.Status, e => e.DisplayName)
            .Own(ChangeKind.User),
        For<LocalCredential>().Own(ChangeKind.User),
        For<ExternalIdentityLink>().Owner(ChangeKind.User, e => e.UserId),
        For<UserTotpEnrollment>().Owner(ChangeKind.User, e => e.UserId, e => e.LastUsedAtUtc, e => e.LastUsedStepCounter),
        For<UserBackupCodeSet>().Owner(ChangeKind.User, e => e.UserId),
        For<UserWebAuthnCredential>().Owner(ChangeKind.User, e => e.UserId, e => e.LastUsedAtUtc, e => e.SignCount),
        For<UserPushDevice>().Owner(ChangeKind.User, e => e.UserId, e => e.LastSeenAtUtc),
        For<UserPresenceDevice>()
            .Group(ConfigGroup.Access, e => e.LogicalDeviceId, e => e.UserId, e => e.DeviceKind, e => e.ReporterLabel)
            .Owner(ChangeKind.User, e => e.UserId)
            .Owner(ChangeKind.Device, e => e.LogicalDeviceId),
        For<Role>()
            .Group(ConfigGroup.Access)
            .Unnamed(ChangeKind.Access),
        For<Permission>()
            .Group(ConfigGroup.Access, e => e.Code)
            .Unnamed(ChangeKind.Access),
        For<RolePermission>()
            .Group(ConfigGroup.Access, e => e.RoleId, e => e.PermissionId)
            .Unnamed(ChangeKind.Access),
        For<UserRole>()
            .Group(ConfigGroup.Access, e => e.UserId, e => e.RoleId)
            .Owner(ChangeKind.Access, e => e.UserId)
            .Owner(ChangeKind.User, e => e.UserId),
        For<DeviceAccessOverride>()
            .Group(ConfigGroup.Access, e => e.UserId, e => e.LogicalDeviceId, e => e.Mode)
            .Owner(ChangeKind.Access, e => e.UserId, e => e.UpdatedAtUtc),
        For<DeviceAccessTimeWindow>()
            .Group(ConfigGroup.Access, e => e.UserId, e => e.LogicalDeviceId, e => e.DayOfWeek, e => e.StartTime, e => e.EndTime)
            .Owner(ChangeKind.Access, e => e.UserId),
        For<SceneAccessOverride>()
            .Group(ConfigGroup.Access, e => e.UserId, e => e.SceneId, e => e.Mode)
            .Owner(ChangeKind.Access, e => e.UserId, e => e.UpdatedAtUtc),
        For<SceneAccessTimeWindow>()
            .Group(ConfigGroup.Access, e => e.UserId, e => e.SceneId, e => e.DayOfWeek, e => e.StartTime, e => e.EndTime)
            .Owner(ChangeKind.Access, e => e.UserId),
        For<PersonalAccessToken>().Own(ChangeKind.Token, e => e.LastUsedAtUtc),
        For<UserSession>().Silent(Sessions),
        For<OneTimeToken>().Silent(Sessions),
        For<WorkloadToken>().Silent(Sessions),
        For<OAuthClientTokenRecord>().Silent(Sessions),
        For<DataProtectionKey>().Silent(Sessions),

        For<BabyMonitorProfile>()
            .Group(ConfigGroup.BabyMonitor, e => e.Version, e => e.CameraDeviceId)
            .Own(ChangeKind.BabyMonitor),
        For<BabyMonitorProfileMember>()
            .Group(ConfigGroup.BabyMonitor)
            .Owner(ChangeKind.BabyMonitor, e => e.ProfileId),

        For<PluginInstallation>()
            .Group(ConfigGroup.Plugins, e => e.RepositoryId, e => e.PluginTypeId, e => e.InstalledVersion, e => e.ArtifactSha256,
                e => e.ArtifactManifestJson, e => e.SignatureStatus)
            .Unnamed(ChangeKind.PluginType),
        For<PluginInstance>()
            .Group(ConfigGroup.Plugins, e => e.PluginTypeId, e => e.IsEnabled, e => e.ConfigRevision, e => e.DisplayName)
            .Group(ConfigGroup.Alerts)
            .Group(ConfigGroup.Deliveries)
            .Own(ChangeKind.PluginInstance),
        For<PluginGrant>()
            .Group(
                ConfigGroup.Plugins, e => e.RepositoryId, e => e.PluginTypeId, e => e.GrantedCodesCsv, e => e.GrantedDeviceTypesCsv,
                e => e.GrantedHostsCsv, e => e.InstalledVersion)
            .Unnamed(ChangeKind.PluginType),
        For<PluginAutoUpdateSubscription>().Unnamed(ChangeKind.PluginType, e => e.LastCheckedUtc),
        For<PluginOperation>()
            .Group(ConfigGroup.Upkeep, e => e.FinishedUtc)
            .Unnamed(ChangeKind.PluginType),
        For<IntegrationStatus>().Owner(ChangeKind.PluginInstance, e => e.PluginInstanceId, e => e.LastSuccessfulCheckAtUtc),
        For<PluginPool>()
            .Group(ConfigGroup.Plugins, e => e.TokenHash)
            .Group(ConfigGroup.Deployments, e => e.ApplicationId, e => e.RequiredProcesses, e => e.Replicas)
            .Unnamed(ChangeKind.PluginPool),
        For<PluginPoolAssignment>()
            .Group(ConfigGroup.Plugins, e => e.PluginTypeId, e => e.PoolId)
            .Unnamed(ChangeKind.PluginPool)
            .Unnamed(ChangeKind.PluginType),
        For<PluginRepository>().Own(ChangeKind.PluginRepository, e => e.LastSyncedAtUtc),
        For<PluginRepositoryRelease>().Owner(ChangeKind.PluginRepository, e => e.RepositoryId),
        For<PluginInstallCount>().Silent(Telemetry),
        For<PluginCacheEntry>().Silent(Caches),
        For<RepositoryCredential>().Own(ChangeKind.RepositoryCredential),
        For<TrustedSigningKey>()
            .Group(
                ConfigGroup.Upkeep, e => e.PublicKeyMlDsa65, e => e.SignedByIdentifier, e => e.Note, e => e.TrustedAtUtc,
                e => e.RevokedAtUtc)
            .Own(ChangeKind.TrustedKey),
        For<ResourceIndex>()
            .Group(ConfigGroup.Indexes, e => e.Name, e => e.Url, e => e.Branch, e => e.Priority, e => e.Enabled, e => e.CredentialId)
            .Own(ChangeKind.ResourceIndex, e => e.ETag, e => e.LastSyncedAtUtc),
        For<ResourceIndexEntry>().Owner(ChangeKind.ResourceIndex, e => e.IndexId, e => e.FetchedAtUtc),

        For<BlueprintRepository>().Unnamed(ChangeKind.Blueprint, e => e.LastFetchedUtc),
        For<BlueprintCacheEntry>().Unnamed(ChangeKind.Blueprint, e => e.FetchedUtc),
        For<BlueprintRepositoryReleaseStaging>().Silent(RunState),
        For<BlueprintInstall>().Unnamed(ChangeKind.Blueprint),
        For<BlueprintInstallation>().Own(ChangeKind.Blueprint),
        For<WidgetRepository>().Unnamed(ChangeKind.Widget, e => e.LastFetchedUtc),
        For<WidgetCacheEntry>().Unnamed(ChangeKind.Widget, e => e.FetchedUtc),
        For<WidgetInstallation>().Own(ChangeKind.Widget),

        For<WorkloadApplication>()
            .Group(ConfigGroup.Deployments, e => e.TypeId, e => e.IsEnabled, e => e.CreatedAtUtc)
            .Own(ChangeKind.Workload),
        For<WorkloadApplicationRelease>().Silent("what a deployed version was, read by the deployer"),
        For<WorkloadInstance>()
            .Group(
                ConfigGroup.Deployments, e => e.GroupInstanceId, e => e.GroupId, e => e.WorkloadId, e => e.State, e => e.StateMessage,
                e => e.Provider, e => e.LastTransitionAtUtc)
            .Unnamed(ChangeKind.Workload, e => e.LastHealthyAtUtc, e => e.UpdatedAtUtc, e => e.Version),
        For<WorkloadGroup>()
            .Group(ConfigGroup.Deployments, e => e.GroupId, e => e.SourceKey, e => e.InstalledVersion)
            .Unnamed(ChangeKind.Workload, e => e.UpdatedAtUtc, e => e.Version),
        For<WorkloadInstallationRecord>().Silent("the identity of the installation"),
        For<RetainedVolume>()
            .Group(
                ConfigGroup.Deployments, e => e.ClaimedByWorkloadInstanceId, e => e.ReattachedAtUtc, e => e.PurgedAtUtc,
                e => e.ResourceName, e => e.VolumeId)
            .Unnamed(ChangeKind.Workload),
        For<WorkloadUpdateIntent>()
            .Group(ConfigGroup.Upkeep, e => e.CompletedAtUtc)
            .Unnamed(ChangeKind.Workload, e => e.Version),
        For<WorkloadUpdateIntentStep>().Unnamed(ChangeKind.Workload, e => e.UpdatedAtUtc),
        For<WorkloadSessionDiagnostics>().Silent(Logs),
        For<WorkloadSettingsRow>()
            .Group(ConfigGroup.Workloads, e => e.Document)
            .Unnamed(ChangeKind.Setting, e => e.UpdatedUtc),

        For<AlertRow>()
            .Group(ConfigGroup.Alerts, e => e.State, e => e.Active, e => e.MetadataJson, e => e.Message)
            .Group(ConfigGroup.Deliveries)
            .Own(
                ChangeKind.Alert, e => e.LastSeenAtUtc, e => e.OccurrenceCount, e => e.DeliveredOccurrence, e => e.DeliveredSeverity),
        For<AlertSuppressionRow>()
            .Group(ConfigGroup.Alerts, e => e.Mode, e => e.UntilUtc)
            .Unnamed(ChangeKind.Alert),
        For<AlertUserDismissalRow>().Owner(ChangeKind.Alert, e => e.AlertId),
        For<AlertUserStateRow>().Silent(Sessions),
        For<AlertDeliveryOutboxRow>()
            .Group(ConfigGroup.Deliveries, e => e.State)
            .Silent(Outbox),
        For<UserNotificationRow>()
            .Group(ConfigGroup.Deliveries)
            .Owner(ChangeKind.Notification, e => e.UserId),

        For<EgressAllowlistEntry>()
            .Group(ConfigGroup.Egress, e => e.Kind, e => e.Pattern, e => e.Enabled)
            .Own(ChangeKind.Egress),
        For<IntegrationSetting>()
            .Group(ConfigGroup.Matter, e => e.ValueJson)
            .Group(ConfigGroup.SignIn, e => e.ValueJson)
            .Group(ConfigGroup.MediaPlane, e => e.ValueJson)
            .Own(ChangeKind.Setting, e => e.UpdatedAtUtc),
        For<RuntimeSettingsEntity>()
            .Group(ConfigGroup.Workloads, e => e.Value)
            .Unnamed(ChangeKind.Setting, e => e.UpdatedUtc),
        For<ObjectStorageProviderEntity>()
            .Group(ConfigGroup.ObjectStorage, e => e.Name, e => e.Kind, e => e.Settings, e => e.SecretCiphertext)
            .Unnamed(ChangeKind.ObjectStorage),
        For<ObjectStorageMigrationEntity>().Own(ChangeKind.ObjectStorage, e => e.CopiedObjects),
        For<ObjectStorageEntity>().Silent("the stored blobs"),

        For<AuditEntry>().Silent(Logs),
        For<BlockedEgressEvent>().Silent(Logs),
        For<DeviceCommandLog>().Silent(Logs),
        For<DeviceEventLog>().Silent(Telemetry),
        For<DeviceStateEvent>().Silent(Telemetry),
        For<TelemetrySample>().Silent(Telemetry),
        For<DeviceTelemetryHourlyRow>().Silent(Telemetry),
        For<MediaPlaneViewerNegotiation>().Silent(Logs),
        For<DeviceModelEvent>().Silent(Logs),
        For<DeviceModelJob>().Silent(RunState),
    ];
}
