using System.Text.Json;
using CmdScale.EntityFrameworkCore.TimescaleDB.Abstractions;
using CmdScale.EntityFrameworkCore.TimescaleDB.Configuration.CompressionPolicy;
using CmdScale.EntityFrameworkCore.TimescaleDB.Configuration.ContinuousAggregate;
using CmdScale.EntityFrameworkCore.TimescaleDB.Configuration.ContinuousAggregatePolicy;
using CmdScale.EntityFrameworkCore.TimescaleDB.Configuration.Hypertable;
using CmdScale.EntityFrameworkCore.TimescaleDB.Configuration.RetentionPolicy;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NpgsqlTypes;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Notifications;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.RuntimeSettings;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using UserPreferencesEntity = Reeve.Domain.Entities.UserPreferences;
using IndexManifestLimits = Reeve.Application.Repositories.IndexManifestLimits;

namespace Reeve.Infrastructure.Persistence;

public class ReeveDbContext : DbContext, IDataProtectionKeyContext
{
    private const string BlueprintsSchema = "blueprints";
    private const string UtilitySchema = "utility";
    private const string TelemetrySchema = "telemetry";
    private const string AutomationSchema = "automation";
    private const string ByteaColumnType = "bytea";
    private const string UpdatedUtcColumn = "updated_utc";
    private const string CreatedAtUtcColumn = "created_at_utc";
    private const string IntegrationSchema = "integration";
    private const string LogicalDeviceIdColumn = "logical_device_id";
    private const string SeverityColumn = "severity";
    private const string PluginInstanceIdColumn = "plugin_instance_id";
    private const string JsonbColumnType = "jsonb";

    public ReeveDbContext(DbContextOptions<ReeveDbContext> options)
        : base(options)
    {
    }

    protected ReeveDbContext(DbContextOptions options)
        : base(options)
    {
    }

    public DbSet<Home> Homes => Set<Home>();

    public DbSet<Room> Rooms => Set<Room>();

    public DbSet<LogicalDevice> LogicalDevices => Set<LogicalDevice>();

    public DbSet<DeviceSource> DeviceSources => Set<DeviceSource>();

    public DbSet<MergeSuggestion> MergeSuggestions => Set<MergeSuggestion>();

    public DbSet<DeviceCapability> DeviceCapabilities => Set<DeviceCapability>();

    public DbSet<DeviceChannelLabel> DeviceChannelLabels => Set<DeviceChannelLabel>();
    public DbSet<DeviceAreaLabel> DeviceAreaLabels => Set<DeviceAreaLabel>();

    public DbSet<DeviceCurrentState> DeviceCurrentStates => Set<DeviceCurrentState>();

    public DbSet<DeviceModelFinding> DeviceModelFindings => Set<DeviceModelFinding>();

    public DbSet<DeviceModelEvent> DeviceModelEvents => Set<DeviceModelEvent>();

    public DbSet<DeviceModelJob> DeviceModelJobs => Set<DeviceModelJob>();

    public DbSet<DeviceCommandLog> DeviceCommandLogs => Set<DeviceCommandLog>();

    public DbSet<IntegrationStatus> IntegrationStatuses => Set<IntegrationStatus>();

    public DbSet<PluginInstance> PluginInstances => Set<PluginInstance>();

    public DbSet<PluginGrant> PluginGrants => Set<PluginGrant>();

    public DbSet<Reeve.Domain.Applications.WorkloadApplication> WorkloadApplications =>
        Set<Reeve.Domain.Applications.WorkloadApplication>();

    public DbSet<Reeve.Domain.Applications.WorkloadApplicationRelease> WorkloadApplicationReleases =>
        Set<Reeve.Domain.Applications.WorkloadApplicationRelease>();

    public DbSet<PluginInstallation> PluginInstallations => Set<PluginInstallation>();

    public DbSet<PluginUninstallTombstone> PluginUninstallTombstones => Set<PluginUninstallTombstone>();

    public DbSet<PluginPool> PluginPools => Set<PluginPool>();

    public DbSet<PluginPoolAssignment> PluginPoolAssignments => Set<PluginPoolAssignment>();


    public DbSet<AlertRow> AlertRows => Set<AlertRow>();
    public DbSet<AlertDeliveryOutboxRow> AlertDeliveryOutbox => Set<AlertDeliveryOutboxRow>();
    public DbSet<UserNotificationRow> UserNotifications => Set<UserNotificationRow>();
    public DbSet<AlertSuppressionRow> AlertSuppressions => Set<AlertSuppressionRow>();
    public DbSet<AlertUserStateRow> AlertUserStates => Set<AlertUserStateRow>();
    public DbSet<AlertUserDismissalRow> AlertUserDismissals => Set<AlertUserDismissalRow>();

    public DbSet<OAuthClientTokenRecord> OAuthClientTokens => Set<OAuthClientTokenRecord>();

    public DbSet<PluginRollTurn> PluginRollTurns => Set<PluginRollTurn>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    public DbSet<EgressAllowlistEntry> EgressAllowlistEntries => Set<EgressAllowlistEntry>();

    public DbSet<BlockedEgressEvent> BlockedEgressEvents => Set<BlockedEgressEvent>();

    public DbSet<DeviceCloudExposure> DeviceCloudExposures => Set<DeviceCloudExposure>();
    public DbSet<SceneBridgeExposure> SceneBridgeExposures => Set<SceneBridgeExposure>();

    public DbSet<User> Users => Set<User>();

    public DbSet<LocalCredential> LocalCredentials => Set<LocalCredential>();

    public DbSet<Role> Roles => Set<Role>();

    public DbSet<Permission> Permissions => Set<Permission>();

    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();

    public DbSet<UserRole> UserRoles => Set<UserRole>();

    public DbSet<UserPreferencesEntity> UserPreferences => Set<UserPreferencesEntity>();

    public DbSet<DeviceAccessOverride> DeviceAccessOverrides => Set<DeviceAccessOverride>();

    public DbSet<DeviceAccessTimeWindow> DeviceAccessTimeWindows => Set<DeviceAccessTimeWindow>();

    public DbSet<SceneAccessOverride> SceneAccessOverrides => Set<SceneAccessOverride>();

    public DbSet<SceneAccessTimeWindow> SceneAccessTimeWindows => Set<SceneAccessTimeWindow>();

    public DbSet<ExternalIdentityLink> ExternalIdentityLinks => Set<ExternalIdentityLink>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<PersonalAccessToken> PersonalAccessTokens => Set<PersonalAccessToken>();

    public DbSet<UserSession> UserSessions => Set<UserSession>();

    public DbSet<OneTimeToken> OneTimeTokens => Set<OneTimeToken>();

    public DbSet<WorkloadToken> WorkloadTokens => Set<WorkloadToken>();

    public DbSet<WorkloadCommand> WorkloadCommands => Set<WorkloadCommand>();

    public DbSet<Reeve.Domain.Workloads.WorkloadSessionDiagnostics> WorkloadSessionDiagnostics
        => Set<Reeve.Domain.Workloads.WorkloadSessionDiagnostics>();

    public DbSet<Reeve.Domain.Workloads.WorkloadSettingsRow> WorkloadSettings
        => Set<Reeve.Domain.Workloads.WorkloadSettingsRow>();

    public DbSet<OnboardingSession> OnboardingSessions => Set<OnboardingSession>();

    public DbSet<UserPushDevice> UserPushDevices => Set<UserPushDevice>();

    public DbSet<TelemetrySample> TelemetrySamples => Set<TelemetrySample>();

    public DbSet<DeviceStateEvent> DeviceStateEvents => Set<DeviceStateEvent>();

    public DbSet<DeviceEventLog> DeviceEventLogs => Set<DeviceEventLog>();

    public DbSet<MediaPlaneViewerNegotiation> MediaPlaneViewerNegotiations => Set<MediaPlaneViewerNegotiation>();

    public DbSet<IntegrationEventLog> IntegrationEventLogs => Set<IntegrationEventLog>();

    public DbSet<IntegrationSetting> IntegrationSettings => Set<IntegrationSetting>();

    public DbSet<UserDashboard> UserDashboards => Set<UserDashboard>();

    public DbSet<SharedDashboard> SharedDashboards => Set<SharedDashboard>();

    public DbSet<UserPinnedDashboard> UserPinnedDashboards => Set<UserPinnedDashboard>();

    public DbSet<Automation> Automations => Set<Automation>();

    public DbSet<AutomationTrigger> AutomationTriggers => Set<AutomationTrigger>();

    public DbSet<TriggerMark> TriggerMarks => Set<TriggerMark>();

    public DbSet<AutomationFolder> AutomationFolders => Set<AutomationFolder>();

    public DbSet<WorkflowEnabledState> WorkflowEnabledStates => Set<WorkflowEnabledState>();

    public DbSet<Scene> Scenes => Set<Scene>();
    public DbSet<SceneDeviceAction> SceneDeviceActions => Set<SceneDeviceAction>();
    public DbSet<BabyMonitorProfile> BabyMonitorProfiles => Set<BabyMonitorProfile>();

    public DbSet<BabyMonitorProfileMember> BabyMonitorProfileMembers => Set<BabyMonitorProfileMember>();

    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<UserLocation> UserLocations => Set<UserLocation>();
    public DbSet<UserPresenceDevice> UserPresenceDevices => Set<UserPresenceDevice>();
    public DbSet<UserGeofenceSignal> UserGeofenceSignals => Set<UserGeofenceSignal>();
    public DbSet<Geofence> Geofences => Set<Geofence>();

    public DbSet<WebhookInvocation> WebhookInvocations => Set<WebhookInvocation>();

    public DbSet<UtilityMeter> UtilityMeters => Set<UtilityMeter>();
    public DbSet<TariffPlan> TariffPlans => Set<TariffPlan>();
    public DbSet<TariffVariable> TariffVariables => Set<TariffVariable>();
    public DbSet<TariffFormula> TariffFormulas => Set<TariffFormula>();
    public DbSet<TariffComponent> TariffComponents => Set<TariffComponent>();
    public DbSet<ScheduledCoefficientRule> ScheduledCoefficientRules => Set<ScheduledCoefficientRule>();

    public DbSet<BlueprintRepository> BlueprintRepositories => Set<BlueprintRepository>();
    public DbSet<BlueprintCacheEntry> BlueprintCacheEntries => Set<BlueprintCacheEntry>();
    public DbSet<BlueprintInstallation> BlueprintInstallations => Set<BlueprintInstallation>();
    public DbSet<BlueprintInstall> BlueprintInstalls => Set<BlueprintInstall>();
    public DbSet<BlueprintRepositoryReleaseStaging> BlueprintRepositoryReleasesStagings => Set<BlueprintRepositoryReleaseStaging>();

    public DbSet<WidgetRepository> WidgetRepositories => Set<WidgetRepository>();
    public DbSet<WidgetCacheEntry> WidgetCacheEntries => Set<WidgetCacheEntry>();
    public DbSet<WidgetInstallation> WidgetInstallations => Set<WidgetInstallation>();

    public DbSet<DiscoveredCandidate> DiscoveredCandidates => Set<DiscoveredCandidate>();

    public DbSet<NodeHardwareInventoryItem> NodeHardwareInventoryItems => Set<NodeHardwareInventoryItem>();

    public DbSet<PluginRepository> PluginRepositories => Set<PluginRepository>();
    public DbSet<PluginRepositoryRelease> PluginRepositoryReleases => Set<PluginRepositoryRelease>();
    public DbSet<RepositoryCredential> RepositoryCredentials => Set<RepositoryCredential>();
    public DbSet<TrustedSigningKey> TrustedSigningKeys => Set<TrustedSigningKey>();

    public DbSet<ResourceIndex> ResourceIndexes => Set<ResourceIndex>();
    public DbSet<ResourceIndexEntry> ResourceIndexEntries => Set<ResourceIndexEntry>();

    public DbSet<PluginInstallCount> PluginInstallCounts => Set<PluginInstallCount>();
    public DbSet<PluginAutoUpdateSubscription> PluginAutoUpdateSubscriptions => Set<PluginAutoUpdateSubscription>();

    public DbSet<UserTotpEnrollment> UserTotpEnrollments => Set<UserTotpEnrollment>();

    public DbSet<UserBackupCodeSet> UserBackupCodeSets => Set<UserBackupCodeSet>();

    public DbSet<UserWebAuthnCredential> UserWebAuthnCredentials => Set<UserWebAuthnCredential>();

    public DbSet<Helper> Helpers => Set<Helper>();

    public DbSet<HelperExpressionDependency> HelperExpressionDependencies => Set<HelperExpressionDependency>();

    internal DbSet<ObjectStorageEntity> ObjectStorageObjects => Set<ObjectStorageEntity>();

    internal DbSet<RuntimeSettingsEntity> RuntimeSettings => Set<RuntimeSettingsEntity>();

    internal DbSet<ObjectStorageMigrationEntity> ObjectStorageMigrations => Set<ObjectStorageMigrationEntity>();

    internal DbSet<ObjectStorageMigrationObjectEntity> ObjectStorageMigrationObjects => Set<ObjectStorageMigrationObjectEntity>();

    internal DbSet<Reeve.Infrastructure.ObjectStorage.Providers.ObjectStorageProviderEntity> ObjectStorageProviders =>
        Set<Reeve.Infrastructure.ObjectStorage.Providers.ObjectStorageProviderEntity>();

    internal DbSet<Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotVersionEntity> AppliedSnapshotVersions =>
        Set<Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotVersionEntity>();

    internal DbSet<Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotHeadEntity> AppliedSnapshotHeads =>
        Set<Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotHeadEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("core");
        modelBuilder.HasPostgresExtension("timescaledb");
        modelBuilder.HasPostgresExtension("pgcrypto");

        modelBuilder.Ignore<DeviceCapabilityDto>();

        modelBuilder.Entity<DataProtectionKey>(builder =>
        {
            builder.ToTable("data_protection_keys", IntegrationSchema);
        });

        ConfigureCoreSchema(modelBuilder);
        ConfigureLogicalDeviceAggregate(modelBuilder);
        ConfigureAuthSchema(modelBuilder);
        ConfigureOnboardingSchema(modelBuilder);
        ConfigureDashboardSchema(modelBuilder);
        ConfigureIntegrationSchema(modelBuilder);
        ConfigureEgressSchema(modelBuilder);
        ConfigureAlertSchema(modelBuilder);
        ConfigureAutomationSchema(modelBuilder);
        ConfigureScenesSchema(modelBuilder);
        ConfigureBabyMonitorSchema(modelBuilder);
        ConfigureTelemetrySchema(modelBuilder);
        ConfigureDeviceModelFindings(modelBuilder);
        ConfigureDeviceModelJobs(modelBuilder);
        ConfigureLocationSchema(modelBuilder);
        ConfigureUtilitySchema(modelBuilder);
        ConfigureBlueprintsSchema(modelBuilder);
        ConfigureWidgetsSchema(modelBuilder);
        ConfigureDiscoverySchema(modelBuilder);
        ConfigurePluginRepositoriesSchema(modelBuilder, supportsTsVector: Database.IsNpgsql());
        ConfigureRepositoryCredentialsSchema(modelBuilder);
        ConfigureResourceIndexSchema(modelBuilder);
        ConfigureHelpersSchema(modelBuilder);
        ConfigureObjectStorageSchema(modelBuilder);
        ConfigureRuntimeSettingsSchema(modelBuilder);
        ConfigureObjectStorageMigrationSchema(modelBuilder);
        ConfigureAppliedSnapshotSchema(modelBuilder);
        ConfigureWorkloadApplicationsSchema(modelBuilder);
        SeedReferenceData(modelBuilder);

        ApplyJsonDocumentConverter(modelBuilder);
        JsonbFunctions.Map(modelBuilder);
        modelBuilder.AddPostgresJsonFunctions();

        base.OnModelCreating(modelBuilder);
    }

    private static void ConfigureAlertSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AlertRow>(b =>
        {
            b.ToTable("alerts", "core", t =>
            {
                t.HasCheckConstraint("ck_alerts_lifecycle", "lifecycle IN ('Condition', 'Event')");
                t.HasCheckConstraint("ck_alerts_state", "state IN ('Open', 'Resolved')");
                t.HasCheckConstraint("ck_alerts_severity", "severity BETWEEN 0 AND 3");
                t.HasCheckConstraint("ck_alerts_acknowledged_severity", "acknowledged_severity IS NULL OR acknowledged_severity BETWEEN 0 AND 3");
                t.HasCheckConstraint("ck_alerts_delivered_severity", "delivered_severity IS NULL OR delivered_severity BETWEEN 0 AND 3");
                t.HasCheckConstraint("ck_alerts_counts", "occurrence > 0 AND occurrence_count > 0 AND attention_epoch > 0");
                t.HasCheckConstraint("ck_alerts_seen_order", "first_seen_at_utc <= last_seen_at_utc");
            });
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64).IsRequired();
            b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(128).IsRequired();
            b.Property(x => x.ParametersJson).HasColumnName("parameters").HasColumnType(JsonbColumnType).IsRequired();
            b.Property(x => x.PluginInstanceId).HasColumnName(PluginInstanceIdColumn);
            b.Property(x => x.Severity).HasColumnName(SeverityColumn).HasConversion<int>();
            b.Property(x => x.Lifecycle).HasColumnName("lifecycle").HasConversion<string>().HasMaxLength(16);
            b.Property(x => x.Message).HasColumnName("message").HasMaxLength(2000).IsRequired();
            b.Property(x => x.FixHint).HasColumnName("fix_hint").HasMaxLength(4000);
            b.Property(x => x.RepairFlowId).HasColumnName("repair_flow_id").HasMaxLength(128);
            b.Property(x => x.DocsUrl).HasColumnName("docs_url").HasMaxLength(2000);
            b.Property(x => x.MetadataJson).HasColumnName("metadata_json").HasColumnType(JsonbColumnType);
            b.Property(x => x.Active).HasColumnName("active");
            b.Property(x => x.State).HasColumnName("state").HasConversion<string>().HasMaxLength(16);
            b.Property(x => x.Occurrence).HasColumnName("occurrence");
            b.Property(x => x.OccurrenceCount).HasColumnName("occurrence_count");
            b.Property(x => x.FirstSeenAtUtc).HasColumnName("first_seen_at_utc");
            b.Property(x => x.LastSeenAtUtc).HasColumnName("last_seen_at_utc");
            b.Property(x => x.ResolvedAtUtc).HasColumnName("resolved_at_utc");
            b.Property(x => x.AttentionEpoch).HasColumnName("attention_epoch");
            b.Property(x => x.AttentionSinceUtc).HasColumnName("attention_since_utc");
            b.Property(x => x.AcknowledgedOccurrence).HasColumnName("acknowledged_occurrence");
            b.Property(x => x.AcknowledgedSeverity).HasColumnName("acknowledged_severity");
            b.Property(x => x.AcknowledgedBy).HasColumnName("acknowledged_by");
            b.Property(x => x.AcknowledgedAtUtc).HasColumnName("acknowledged_at_utc");
            b.Property(x => x.DeliveredOccurrence).HasColumnName("delivered_occurrence");
            b.Property(x => x.DeliveredSeverity).HasColumnName("delivered_severity");
            b.Property(x => x.SubjectDeviceId).HasColumnName("subject_device_id").HasComputedColumnSql("parameters ->> 'deviceId'", stored: true);
            b.Property(x => x.SubjectAutomationId).HasColumnName("subject_automation_id").HasComputedColumnSql("parameters ->> 'automationId'", stored: true);
            b.HasIndex(x => x.SubjectDeviceId).HasDatabaseName("ix_alerts_subject_device").HasFilter("subject_device_id IS NOT NULL");
            b.HasIndex(x => x.SubjectAutomationId).HasDatabaseName("ix_alerts_subject_automation").HasFilter("subject_automation_id IS NOT NULL");
            b.HasIndex(x => x.Fingerprint).HasDatabaseName("ux_alerts_fingerprint").IsUnique();
            b.HasIndex(x => new { x.Active, x.LastSeenAtUtc }).HasDatabaseName("ix_alerts_retention");
            b.HasIndex(x => x.PluginInstanceId).HasDatabaseName("ix_alerts_plugin_instance");
            b.HasOne<PluginInstance>().WithMany().HasForeignKey(x => x.PluginInstanceId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<User>().WithMany().HasForeignKey(x => x.AcknowledgedBy).OnDelete(DeleteBehavior.SetNull);
        });
        modelBuilder.Entity<UserNotificationRow>(b =>
        {
            b.ToTable("user_notifications", "core");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            b.Property(x => x.UserId).HasColumnName("user_id");
            b.Property(x => x.Title).HasColumnName("title").HasMaxLength(200).IsRequired();
            b.Property(x => x.Message).HasColumnName("message").HasMaxLength(4000).IsRequired();
            b.Property(x => x.Level).HasColumnName("level").HasMaxLength(16).IsRequired();
            b.Property(x => x.CameraMediaJson).HasColumnName("camera_media").HasColumnType(JsonbColumnType);
            b.Property(x => x.CreatedAtUtc).HasColumnName(CreatedAtUtcColumn).HasDefaultValueSql("now()");
            b.HasIndex(x => new { x.UserId, x.Id }).HasDatabaseName("ix_user_notifications_user");
            b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AlertDeliveryOutboxRow>(b =>
        {
            b.ToTable("alert_delivery_outbox", "core", t =>
            {
                t.HasCheckConstraint("ck_alert_delivery_outbox_severity", "severity BETWEEN 0 AND 3");
                t.HasCheckConstraint("ck_alert_delivery_outbox_parent", "num_nonnulls(alert_id, user_notification_id) = 1");
                t.HasCheckConstraint("ck_alert_delivery_outbox_state", "state IN ('Pending', 'Sent', 'Failed', 'Skipped', 'Superseded')");
            });
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            b.Property(x => x.AlertId).HasColumnName("alert_id");
            b.Property(x => x.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64);
            b.Property(x => x.Occurrence).HasColumnName("occurrence");
            b.Property(x => x.Severity).HasColumnName(SeverityColumn);
            b.Property(x => x.UserNotificationId).HasColumnName("user_notification_id");
            b.Property(x => x.SinkInstanceId).HasColumnName("sink_instance_id");
            b.Property(x => x.Title).HasColumnName("title").HasMaxLength(200).IsRequired();
            b.Property(x => x.Message).HasColumnName("message").HasMaxLength(4000).IsRequired();
            b.Property(x => x.Level).HasColumnName("level").HasMaxLength(16).IsRequired();
            b.Property(x => x.State).HasColumnName("state").HasMaxLength(16).IsRequired();
            b.Property(x => x.Attempts).HasColumnName("attempts");
            b.Property(x => x.NextAttemptAtUtc).HasColumnName("next_attempt_at_utc").HasDefaultValueSql("now()");
            b.Property(x => x.ClaimToken).HasColumnName("claim_token");
            b.Property(x => x.ClaimedUntilUtc).HasColumnName("claimed_until_utc");
            b.Property(x => x.CreatedAtUtc).HasColumnName(CreatedAtUtcColumn).HasDefaultValueSql("now()");
            b.Property(x => x.ExpiresAtUtc).HasColumnName("expires_at_utc").HasDefaultValueSql("now() + interval '24 hours'");
            b.Property(x => x.CompletedAtUtc).HasColumnName("completed_at_utc");
            b.Property(x => x.LastError).HasColumnName("last_error").HasMaxLength(2000);
            b.HasIndex(x => new { x.AlertId, x.Occurrence, x.Severity, x.SinkInstanceId })
                .HasDatabaseName("ux_alert_delivery_outbox_alert_occurrence_severity_sink").IsUnique();
            b.HasIndex(x => new { x.UserNotificationId, x.SinkInstanceId })
                .HasDatabaseName("ux_alert_delivery_outbox_user_notification_sink").IsUnique()
                .HasFilter("user_notification_id IS NOT NULL");
            b.HasIndex(x => x.NextAttemptAtUtc).HasDatabaseName("ix_alert_delivery_outbox_pending")
                .HasFilter("state = 'Pending'");
            b.HasIndex(x => x.CompletedAtUtc).HasDatabaseName("ix_alert_delivery_outbox_completed")
                .HasFilter("state <> 'Pending'");
            b.HasIndex(x => x.SinkInstanceId).HasDatabaseName("ix_alert_delivery_outbox_sink_instance");
            b.HasOne<AlertRow>().WithMany().HasForeignKey(x => x.AlertId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<UserNotificationRow>().WithMany().HasForeignKey(x => x.UserNotificationId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<PluginInstance>().WithMany().HasForeignKey(x => x.SinkInstanceId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AlertSuppressionRow>(b =>
        {
            b.ToTable("alert_suppressions", "core", t =>
            {
                t.HasCheckConstraint("ck_alert_suppressions_severity", "severity BETWEEN 0 AND 3");
                t.HasCheckConstraint("ck_alert_suppressions_until", "mode IN ('Snoozed', 'Silenced') AND (mode = 'Snoozed') = (until_utc IS NOT NULL)");
            });
            b.HasKey(x => new { x.Fingerprint, x.Mode });
            b.Property(x => x.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64);
            b.Property(x => x.Mode).HasColumnName("mode").HasConversion<string>().HasMaxLength(16);
            b.Property(x => x.Severity).HasColumnName(SeverityColumn).HasConversion<int>();
            b.Property(x => x.UntilUtc).HasColumnName("until_utc");
            b.Property(x => x.PluginInstanceId).HasColumnName(PluginInstanceIdColumn);
            b.Property(x => x.SetBy).HasColumnName("set_by");
            b.Property(x => x.SetAtUtc).HasColumnName("set_at_utc");
            b.Property(x => x.Note).HasColumnName("note").HasMaxLength(1000);
            b.HasIndex(x => x.UntilUtc).HasDatabaseName("ix_alert_suppressions_expiry").HasFilter("mode = 'Snoozed'");
            b.HasIndex(x => x.PluginInstanceId).HasDatabaseName("ix_alert_suppressions_plugin_instance");
            b.HasOne<PluginInstance>().WithMany().HasForeignKey(x => x.PluginInstanceId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<User>().WithMany().HasForeignKey(x => x.SetBy).OnDelete(DeleteBehavior.SetNull);
        });
        modelBuilder.Entity<AlertUserStateRow>(b =>
        {
            b.ToTable("alert_user_state", "core");
            b.HasKey(x => x.UserId);
            b.Property(x => x.UserId).HasColumnName("user_id");
            b.Property(x => x.LastSignInAtUtc).HasColumnName("last_sign_in_at_utc");
            b.Property(x => x.PreviousSignInAtUtc).HasColumnName("previous_sign_in_at_utc");
            b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AlertUserDismissalRow>(b =>
        {
            b.ToTable("alert_user_dismissals", "core");
            b.HasKey(x => new { x.UserId, x.AlertId, x.AttentionEpoch });
            b.Property(x => x.UserId).HasColumnName("user_id");
            b.Property(x => x.AlertId).HasColumnName("alert_id");
            b.Property(x => x.AttentionEpoch).HasColumnName("attention_epoch");
            b.HasIndex(x => x.AlertId).HasDatabaseName("ix_alert_user_dismissals_alert");
            b.HasOne<AlertRow>().WithMany().HasForeignKey(x => x.AlertId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void ConfigureDeviceModelFindings(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DeviceModelFinding>(builder =>
        {
            builder.ToTable("device_model_findings", "core");
            builder.HasKey(finding => finding.Id);
            builder.Property(finding => finding.Id).HasColumnName("id");
            builder.Property(finding => finding.DeviceId).HasColumnName("device_id");
            builder.Property(finding => finding.ObjectType).HasColumnName("object_type").HasMaxLength(32).IsRequired();
            builder.Property(finding => finding.ObjectId).HasColumnName("object_id");
            builder.Property(finding => finding.Reference).HasColumnName("reference").HasMaxLength(256).IsRequired();
            builder.Property(finding => finding.Code).HasColumnName("code").HasMaxLength(96).IsRequired();
            builder.Property(finding => finding.Message).HasColumnName("message").HasMaxLength(512).IsRequired();
            builder.Property(finding => finding.Severity).HasColumnName(SeverityColumn).HasConversion<string>().HasMaxLength(16).IsRequired();
            builder.Property(finding => finding.ModelEventId).HasColumnName("model_event_id");
            builder.Property(finding => finding.CreatedAtUtc).HasColumnName("created_at").IsRequired();
            builder.Property(finding => finding.ClearedAtUtc).HasColumnName("cleared_at");
            builder.Property(finding => finding.ChannelLabel).HasColumnName("channel_label").HasMaxLength(256);
            builder.HasIndex(finding => new { finding.DeviceId, finding.ObjectType, finding.ObjectId, finding.Reference, finding.Code })
                .HasDatabaseName("ix_device_model_findings_active")
                .IsUnique()
                .HasFilter("cleared_at IS NULL");
            builder.HasIndex(finding => new { finding.ObjectType, finding.ObjectId })
                .HasDatabaseName("ix_device_model_findings_object_active")
                .HasFilter("cleared_at IS NULL");
            builder.HasOne<LogicalDevice>()
                .WithMany()
                .HasForeignKey(finding => finding.DeviceId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void ConfigureDeviceModelJobs(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DeviceModelEvent>(builder =>
        {
            builder.ToTable("device_model_events", "core");
            builder.HasKey(e => e.Id);
            builder.Property(e => e.Id).HasColumnName("id");
            builder.Property(e => e.DeviceId).HasColumnName("device_id");
            builder.Property(e => e.SourceId).HasColumnName("source_id");
            builder.Property(e => e.Origin).HasColumnName("origin").HasMaxLength(32).IsRequired();
            builder.Property(e => e.Classification).HasColumnName("classification").HasMaxLength(32).IsRequired();
            builder.Property(e => e.OldDescriptor).HasColumnName("old_descriptor").HasColumnType(JsonbColumnType);
            builder.Property(e => e.NewDescriptor).HasColumnName("new_descriptor").HasColumnType(JsonbColumnType);
            builder.Property(e => e.Deltas).HasColumnName("deltas").HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(e => e.Rewrites).HasColumnName("rewrites").HasColumnType(JsonbColumnType).HasDefaultValueSql("'[]'::jsonb").IsRequired();
            builder.Property(e => e.Exposure).HasColumnName("exposure").HasColumnType(JsonbColumnType);
            builder.Property(e => e.CreatedAtUtc).HasColumnName("created_at");
            builder.HasIndex(e => new { e.DeviceId, e.CreatedAtUtc }).HasDatabaseName("ix_device_model_events_device_created");
            builder.HasIndex(e => e.CreatedAtUtc).HasDatabaseName("ix_device_model_events_created");
        });
        modelBuilder.Entity<DeviceModelJob>(builder =>
        {
            builder.ToTable("device_model_jobs", "core");
            builder.HasKey(j => j.Id);
            builder.Property(j => j.Id).HasColumnName("id");
            builder.Property(j => j.Kind).HasColumnName("kind").HasMaxLength(24).IsRequired();
            builder.Property(j => j.SourceId).HasColumnName("source_id");
            builder.Property(j => j.DeviceId).HasColumnName("device_id");
            builder.Property(j => j.Options).HasColumnName("options").HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(j => j.RequesterId).HasColumnName("requester_id");
            builder.Property(j => j.State).HasColumnName("state").HasMaxLength(24).IsRequired();
            builder.Property(j => j.ResultReason).HasColumnName("result_reason").HasMaxLength(96);
            builder.Property(j => j.Attempts).HasColumnName("attempts");
            builder.Property(j => j.ClaimedBy).HasColumnName("claimed_by").HasMaxLength(128);
            builder.Property(j => j.LeaseUntilUtc).HasColumnName("lease_until");
            builder.Property(j => j.DeadlineUtc).HasColumnName("deadline");
            builder.Property(j => j.ModelEventId).HasColumnName("model_event_id");
            builder.PrimitiveCollection(j => j.ChangedKeys).HasColumnName("changed_keys").HasColumnType("text[]");
            builder.Property(j => j.CreatedAtUtc).HasColumnName("created_at");
            builder.Property(j => j.UpdatedAtUtc).HasColumnName("updated_at");
            builder.Property(j => j.NextAttemptAtUtc).HasColumnName("next_attempt_at");
            builder.HasIndex(j => j.ModelEventId).HasDatabaseName("ux_device_model_jobs_revalidate_event").IsUnique()
                .HasFilter("kind = 'revalidate' AND model_event_id IS NOT NULL");
            builder.HasIndex(j => j.SourceId).HasDatabaseName("ux_device_model_jobs_redescribe_open_source").IsUnique()
                .HasFilter("kind = 'redescribe' AND state IN ('queued', 'running')");
            builder.HasIndex(j => new { j.State, j.NextAttemptAtUtc, j.CreatedAtUtc }).HasDatabaseName("ix_device_model_jobs_claim");
            builder.HasIndex(j => j.DeviceId).HasDatabaseName("ux_device_model_jobs_passthrough_open_device").IsUnique()
                .HasFilter("kind = 'revalidate' AND model_event_id IS NULL AND state = 'queued'");
            builder.HasIndex(j => j.DeviceId, "ux_device_model_jobs_settle_open_device").HasDatabaseName("ux_device_model_jobs_settle_open_device").IsUnique()
                .HasFilter("kind = 'settle' AND state = 'queued'");
        });
    }

    private void ApplyJsonDocumentConverter(ModelBuilder modelBuilder)
    {
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite" ||
            Database.ProviderName == "Microsoft.EntityFrameworkCore.InMemory")
        {
            var converter = CreateJsonDocumentConverter();
            var comparer = CreateJsonDocumentComparer();

            ApplyJsonDocumentColumns(modelBuilder, converter, comparer);
        }
    }

    private static ValueConverter<JsonDocument?, string> CreateJsonDocumentConverter() =>
        new(
            v => v == null ? "{}" : v.RootElement.GetRawText(),
            v => string.IsNullOrWhiteSpace(v) ? JsonDocument.Parse("{}") : JsonDocument.Parse(v, default));

    private static ValueComparer<JsonDocument?> CreateJsonDocumentComparer() =>
        new(
            (l, r) => JsonDocumentEqualityComparer.Instance.Equals(l, r),
            v => JsonDocumentEqualityComparer.Instance.GetHashCode(v),
            v => v == null ? null : JsonDocument.Parse(v.RootElement.GetRawText(), default));

    private static void ApplyJsonDocumentColumns(
        ModelBuilder modelBuilder,
        ValueConverter<JsonDocument?, string> converter,
        ValueComparer<JsonDocument?> comparer)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(JsonDocument))
                {
                    property.SetValueConverter(converter);
                    property.SetValueComparer(comparer);
                    property.SetColumnType("TEXT");
                }
            }
        }
    }

    private sealed class JsonDocumentEqualityComparer : IEqualityComparer<JsonDocument?>
    {
        public static readonly JsonDocumentEqualityComparer Instance = new();

        public bool Equals(JsonDocument? x, JsonDocument? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x == null || y == null) return false;
            return x.RootElement.GetRawText() == y.RootElement.GetRawText();
        }

        public int GetHashCode(JsonDocument? obj) => obj?.RootElement.GetRawText().GetHashCode() ?? 0;
    }

    private static void ConfigureCoreSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Home>(builder =>
        {
            builder.ToTable("homes", "core");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.TimeZoneId)
                .HasColumnName("time_zone_id")
                .HasMaxLength(64)
                .IsRequired()
                .HasDefaultValue("Etc/UTC");
            builder.Property(entity => entity.Locale)
                .HasColumnName("locale")
                .HasMaxLength(16);
            builder.Property(entity => entity.Currency)
                .HasColumnName("currency")
                .HasMaxLength(8);
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
        });

        modelBuilder.Entity<Room>(builder =>
        {
            builder.ToTable("rooms", "core");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Icon).HasMaxLength(64);
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.HasOne(entity => entity.Home)
                .WithMany(entity => entity.Rooms)
                .HasForeignKey(entity => entity.HomeId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.HomeId, entity.Name }).IsUnique();
        });

        modelBuilder.Entity<DeviceCapability>(builder =>
        {
            builder.ToTable("device_capabilities", "core");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.CapabilityKey).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.DisplayName).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.FriendlyName).HasMaxLength(200);
            builder.Property(entity => entity.Unit).HasMaxLength(32);
            builder.Property(entity => entity.AllowedValuesJson).HasColumnType(JsonbColumnType);
            builder.HasOne(entity => entity.LogicalDevice)
                .WithMany(entity => entity.Capabilities)
                .HasForeignKey(entity => entity.LogicalDeviceId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.LogicalDeviceId, entity.CapabilityKey }).IsUnique();
        });

        modelBuilder.Entity<DeviceChannelLabel>(builder =>
        {
            builder.ToTable("device_channel_labels", "core");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.CapabilityKey).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.FriendlyName).HasMaxLength(200).IsRequired();
            builder.HasOne(entity => entity.LogicalDevice)
                .WithMany(entity => entity.ChannelLabels)
                .HasForeignKey(entity => entity.LogicalDeviceId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.LogicalDeviceId, entity.CapabilityKey, entity.ChannelIndex }).IsUnique();
        });

        modelBuilder.Entity<DeviceAreaLabel>(builder =>
        {
            builder.ToTable("device_area_labels", "core");
            builder.HasKey(entity => new { entity.LogicalDeviceId, entity.AreaId });
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.AreaId).HasMaxLength(DeviceAreaLabel.MaxAreaIdLength).IsRequired();
            builder.Property(entity => entity.Label).HasMaxLength(DeviceAreaLabel.MaxLabelLength).IsRequired();
            builder.HasOne<LogicalDevice>()
                .WithMany()
                .HasForeignKey(entity => entity.LogicalDeviceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeviceCurrentState>(builder =>
        {
            builder.ToTable("device_current_states", "core");
            builder.HasKey(entity => entity.DeviceSourceId);
            builder.Property(entity => entity.DeviceSourceId).HasColumnName("device_source_id");
            builder.Property(entity => entity.RawPayloadJson).HasColumnName("raw_payload_json").HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.TypedStateJson).HasColumnName("typed_state_json").HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.CapabilityDescriptorJson).HasColumnName("capability_descriptor_json").HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.CapturedAtUtc).IsRequired();
            builder.Property(entity => entity.LastSeenAtUtc).IsRequired();
            builder.Property(entity => entity.SourceObservedAtUtc).HasColumnName("source_observed_at_utc");
            builder.Property(entity => entity.StateVersion)
                .HasColumnName("state_version")
                .HasDefaultValue(0L)
                .ValueGeneratedOnAddOrUpdate();
            builder.HasOne(entity => entity.DeviceSource)
                .WithOne(entity => entity.CurrentState)
                .HasForeignKey<DeviceCurrentState>(entity => entity.DeviceSourceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeviceCommandLog>(builder =>
        {
            builder.ToTable("device_command_logs", "core");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.DeviceSourceId).HasColumnName("device_source_id");
            builder.HasOne<DeviceSource>()
                .WithMany()
                .HasForeignKey(entity => entity.DeviceSourceId)
                .OnDelete(DeleteBehavior.SetNull);
            builder.HasIndex(entity => entity.DeviceSourceId);
            builder.Property(entity => entity.CommandName).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.PayloadJson).HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.FailureReason).HasMaxLength(500);
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.HasOne(entity => entity.LogicalDevice)
                .WithMany(entity => entity.CommandLogEntries)
                .HasForeignKey(entity => entity.LogicalDeviceId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.LogicalDeviceId, entity.CreatedAtUtc }).IsDescending(false, true);
            builder.HasIndex(entity => entity.CreatedAtUtc, "IX_device_command_logs_created_at_utc");
            builder.HasIndex(entity => entity.CreatedAtUtc, "IX_device_command_logs_pending_created_at_utc")
                .HasFilter("\"Status\" = 0")
                .HasDatabaseName("IX_device_command_logs_pending_created_at_utc");
        });
    }

    private static void ConfigureOnboardingSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OnboardingSession>(builder =>
        {
            builder.ToTable("onboarding_sessions", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Ignore(entity => entity.IsTerminal);
            builder.Property(entity => entity.Id).HasMaxLength(128).ValueGeneratedNever();
            builder.Property(entity => entity.PrincipalId).IsRequired();
            builder.Property(entity => entity.Kind).HasMaxLength(64).IsRequired();
            builder.Property(entity => entity.PluginInstanceId).IsRequired();
            builder.Property(entity => entity.Status)
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();
            builder.Property(entity => entity.NodeId).HasMaxLength(256);
            builder.Property(entity => entity.FailureKind)
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();
            builder.Property(entity => entity.FailureReason).HasMaxLength(OnboardingSession.MaxFailureReasonLength);
            builder.Property(entity => entity.DeviceRef).HasMaxLength(256);
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.LastActivityAtUtc).IsRequired();
            builder.Property(entity => entity.CommissioningStartedAtUtc);
            builder.Property(entity => entity.NodeCommissionedAtUtc);
            builder.Property(entity => entity.CompletedAtUtc);
            builder.Property(entity => entity.Version).IsConcurrencyToken().IsRequired();
            builder.HasIndex(entity => new { entity.PrincipalId, entity.Status })
                .HasDatabaseName("ix_onboarding_sessions_principal_id_status");
            builder.HasIndex(entity => new { entity.Status, entity.LastActivityAtUtc })
                .HasDatabaseName("ix_onboarding_sessions_status_last_activity_at_utc");
            builder.HasIndex(entity => new { entity.Status, entity.CommissioningStartedAtUtc })
                .HasDatabaseName("ix_onboarding_sessions_status_commissioning_started_at_utc");
        });
    }

    private static void ConfigureAuthSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(builder =>
        {
            builder.ToTable("users", "auth");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.UserName).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.NormalizedUserName).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.DisplayName).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Email).HasMaxLength(320);
            builder.Property(entity => entity.OnboardingCompletedAtUtc).HasColumnName("onboarding_completed_at_utc");
            builder.Property<int>("FailedLoginAttempts").HasDefaultValue(0);
            builder.Property<DateTimeOffset?>("LockoutUntil");
            builder.Property<DateTimeOffset?>("LastFailedLoginAt");
            builder.HasIndex(entity => entity.NormalizedUserName).IsUnique();
        });

        modelBuilder.Entity<LocalCredential>(builder =>
        {
            builder.ToTable("local_credentials", "auth");
            builder.HasKey(entity => entity.UserId);
            builder.Property(entity => entity.PasswordHash).HasMaxLength(500).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithOne(entity => entity.LocalCredential)
                .HasForeignKey<LocalCredential>(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Role>(builder =>
        {
            builder.ToTable("roles", "auth");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.NormalizedName).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.Description).HasMaxLength(500).IsRequired();
            builder.HasIndex(entity => entity.NormalizedName).IsUnique();
        });

        modelBuilder.Entity<Permission>(builder =>
        {
            builder.ToTable("permissions", "auth");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Code).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.DisplayName).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Description).HasMaxLength(500).IsRequired();
            builder.HasIndex(entity => entity.Code).IsUnique();
        });

        modelBuilder.Entity<RolePermission>(builder =>
        {
            builder.ToTable("role_permissions", "auth");
            builder.HasKey(entity => new { entity.RoleId, entity.PermissionId });
            builder.HasOne(entity => entity.Role)
                .WithMany(entity => entity.RolePermissions)
                .HasForeignKey(entity => entity.RoleId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasOne(entity => entity.Permission)
                .WithMany(entity => entity.RolePermissions)
                .HasForeignKey(entity => entity.PermissionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserRole>(builder =>
        {
            builder.ToTable("user_roles", "auth");
            builder.HasKey(entity => new { entity.UserId, entity.RoleId });
            builder.Property(entity => entity.AssignedAtUtc).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithMany(entity => entity.UserRoles)
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasOne(entity => entity.Role)
                .WithMany(entity => entity.UserRoles)
                .HasForeignKey(entity => entity.RoleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserPreferencesEntity>(builder =>
        {
            builder.ToTable("user_preferences", "auth");
            builder.HasKey(entity => entity.UserId);

            var favoritesConverter = new ValueConverter<IReadOnlyCollection<Guid>, string>(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => JsonSerializer.Deserialize<List<Guid>>(v, (JsonSerializerOptions?)null) ?? new List<Guid>());

            var favoritesComparer = new ValueComparer<IReadOnlyCollection<Guid>>(
                (c1, c2) => (c1 == null && c2 == null) || (c1 != null && c2 != null && c1.SequenceEqual(c2)),
                c => c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
                c => c.ToList());

            builder.Property(entity => entity.FavoriteDeviceIds)
                .HasField("favoriteDeviceIds")
                .HasConversion(favoritesConverter)
                .Metadata.SetValueComparer(favoritesComparer);
            builder.Property(entity => entity.FavoriteDeviceIds)
                .HasColumnName("favorite_device_ids")
                .HasColumnType(JsonbColumnType)
                .IsRequired();
            builder.Property(entity => entity.CustomProperties)
                .HasColumnName("custom_properties")
                .HasColumnType(JsonbColumnType)
                .IsRequired()
                .HasDefaultValue("{}");
            builder.HasOne(entity => entity.User)
                .WithOne()
                .HasForeignKey<UserPreferencesEntity>(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeviceAccessOverride>(builder =>
        {
            builder.ToTable("device_access_overrides", "auth");
            builder.HasKey(entity => new { entity.UserId, entity.LogicalDeviceId });
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasOne(entity => entity.LogicalDevice)
                .WithMany()
                .HasForeignKey(entity => entity.LogicalDeviceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeviceAccessTimeWindow>(builder =>
        {
            builder.ToTable("device_access_time_windows", "auth");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.DayOfWeek).IsRequired();
            builder.Property(entity => entity.StartTime).IsRequired();
            builder.Property(entity => entity.EndTime).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasOne(entity => entity.LogicalDevice)
                .WithMany()
                .HasForeignKey(entity => entity.LogicalDeviceId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.UserId, entity.LogicalDeviceId });
        });

        modelBuilder.Entity<SceneAccessOverride>(builder =>
        {
            builder.ToTable("scene_access_overrides", "auth");
            builder.HasKey(entity => new { entity.UserId, entity.SceneId });
            builder.Property(entity => entity.SceneId).HasColumnName("scene_id");
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasOne(entity => entity.Scene)
                .WithMany()
                .HasForeignKey(entity => entity.SceneId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SceneAccessTimeWindow>(builder =>
        {
            builder.ToTable("scene_access_time_windows", "auth");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.SceneId).HasColumnName("scene_id");
            builder.Property(entity => entity.DayOfWeek).IsRequired();
            builder.Property(entity => entity.StartTime).IsRequired();
            builder.Property(entity => entity.EndTime).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasOne(entity => entity.Scene)
                .WithMany()
                .HasForeignKey(entity => entity.SceneId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.UserId, entity.SceneId });
        });

        modelBuilder.Entity<ExternalIdentityLink>(builder =>
        {
            builder.ToTable("external_identity_links", "auth");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Issuer).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Subject).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.ProviderName).HasMaxLength(200);
            builder.Property(entity => entity.LinkedAtUtc).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithMany(entity => entity.ExternalIdentityLinks)
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.Issuer, entity.Subject }).IsUnique();
        });

        modelBuilder.Entity<RefreshToken>(builder =>
        {
            builder.ToTable("refresh_tokens", "auth");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.TokenHash).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.RevocationReason).HasMaxLength(200);
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => entity.TokenHash).IsUnique();
            builder.HasIndex(entity => new { entity.UserId, entity.TokenFamilyId });
        });

        modelBuilder.Entity<PersonalAccessToken>(builder =>
        {
            builder.ToTable("personal_access_tokens", "auth", tb =>
            {
                tb.HasCheckConstraint(
                    "CK_personal_access_tokens_scopes_shape",
                    "\"ScopesJson\" IS NULL OR ("
                        + "jsonb_typeof(\"ScopesJson\") = 'object' "
                        + "AND \"ScopesJson\" ? 'permissions' "
                        + "AND jsonb_typeof(\"ScopesJson\" -> 'permissions') = 'array' "
                        + "AND \"ScopesJson\" ? 'devices' "
                        + "AND jsonb_typeof(\"ScopesJson\" -> 'devices') = 'object' "
                        + "AND (\"ScopesJson\" -> 'devices') ? 'mode' "
                        + "AND jsonb_typeof((\"ScopesJson\" -> 'devices') -> 'mode') = 'string' "
                        + "AND ((\"ScopesJson\" -> 'devices') ->> 'mode') IN ('all','groups','devices')"
                    + ")");
                tb.HasCheckConstraint(
                    "CK_personal_access_tokens_ip_allowlist_shape",
                    "\"IpAllowlistJson\" IS NULL OR ("
                        + "jsonb_typeof(\"IpAllowlistJson\") = 'array' "
                        + "AND jsonb_array_length(\"IpAllowlistJson\") > 0"
                    + ")");
            });
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.TokenHash).HasColumnType("char(64)").HasMaxLength(64).IsRequired();
            builder.Property(entity => entity.Prefix).HasColumnType("char(8)").HasMaxLength(8).IsRequired();
            builder.Property(entity => entity.ScopesJson).HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.IpAllowlistJson).HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.Notes).HasMaxLength(500);
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => entity.TokenHash)
                .IsUnique()
                .HasDatabaseName("ix_personal_access_tokens_token_hash");
            builder.HasIndex(entity => new { entity.UserId, entity.RevokedAtUtc })
                .HasDatabaseName("ix_personal_access_tokens_user_id_revoked_at_utc");
        });

        modelBuilder.Entity<WorkloadToken>(builder =>
        {
            builder.ToTable("workload_tokens", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.InstanceId).IsRequired();
            builder.Property(entity => entity.TokenHash).HasColumnType("char(64)").HasMaxLength(64).IsRequired();
            builder.Property(entity => entity.Prefix).HasColumnType("char(8)").HasMaxLength(8).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.HasIndex(entity => entity.TokenHash)
                .IsUnique()
                .HasDatabaseName("ix_workload_tokens_token_hash");
            builder.HasIndex(entity => entity.InstanceId)
                .HasDatabaseName("ix_workload_tokens_instance_id");
        });

        modelBuilder.Entity<WorkloadCommand>(builder =>
        {
            builder.ToTable("workload_commands", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.InstanceId).IsRequired();
            builder.Property(entity => entity.Kind).HasMaxLength(128).IsRequired();
            builder.Property(entity => entity.CorrelationId).IsRequired();
            builder.Property(entity => entity.PayloadJson).HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.State)
                .HasConversion<string>()
                .HasMaxLength(16)
                .IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.RespondedAtUtc);
            builder.Property(entity => entity.ResponseJson).HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.Error).HasMaxLength(1024);
            builder.Property(entity => entity.ErrorCode).HasMaxLength(128);
            builder.Property(entity => entity.Version).IsConcurrencyToken().IsRequired();
            builder.HasIndex(entity => new { entity.InstanceId, entity.State })
                .HasDatabaseName("ix_workload_commands_instance_id_state");
            builder.HasIndex(entity => new { entity.InstanceId, entity.CorrelationId })
                .HasDatabaseName("ix_workload_commands_instance_id_correlation_id");
        });

        modelBuilder.Entity<Reeve.Domain.Workloads.WorkloadSessionDiagnostics>(builder =>
        {
            builder.ToTable("workload_session_diagnostics", IntegrationSchema);
            builder.HasKey(entity => entity.InstanceId);
            builder.Property(entity => entity.InstanceId).ValueGeneratedNever();
            builder.Property(entity => entity.LastAttemptState)
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();
            builder.Property(entity => entity.LastAttemptAtUtc);
            builder.Property(entity => entity.LastAttemptDetail)
                .HasMaxLength(Reeve.Domain.Workloads.WorkloadSessionDiagnostics.MaxDetailLength);
            builder.Property(entity => entity.LastDisconnectCause)
                .HasConversion<string>()
                .HasMaxLength(32)
                .IsRequired();
            builder.Property(entity => entity.LastDisconnectAtUtc);
            builder.Property(entity => entity.LastDisconnectDetail)
                .HasMaxLength(Reeve.Domain.Workloads.WorkloadSessionDiagnostics.MaxDetailLength);
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
        });

        modelBuilder.Entity<Reeve.Domain.Workloads.WorkloadSettingsRow>(builder =>
        {
            builder.ToTable("workload_settings", IntegrationSchema);
            builder.HasKey(entity => entity.Feature);
            builder.Property(entity => entity.Feature).HasColumnName("feature").HasMaxLength(64).ValueGeneratedNever();
            builder.Property(entity => entity.Document).HasColumnName("document").HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(entity => entity.UpdatedUtc).HasColumnName(UpdatedUtcColumn).IsRequired();
        });

        modelBuilder.Entity<UserPushDevice>(builder =>
        {
            builder.ToTable("user_push_devices", "auth");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Platform).HasMaxLength(50).IsRequired();
            builder.Property(entity => entity.Token).HasMaxLength(500).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.LastSeenAtUtc).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.UserId, entity.Token }).IsUnique();
        });

        modelBuilder.Entity<UserTotpEnrollment>(builder =>
        {
            builder.ToTable("user_totp_enrollments", "auth");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.SecretCiphertext).HasColumnType(ByteaColumnType).IsRequired();
            builder.Property(entity => entity.EnrolledAtUtc).IsRequired();
            builder.Property(entity => entity.ConfirmedAtUtc);
            builder.Property(entity => entity.LastUsedAtUtc);
            builder.Property(entity => entity.LastUsedStepCounter).IsConcurrencyToken();
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => entity.UserId)
                .IsUnique()
                .HasDatabaseName("ix_user_totp_enrollments_user_id");
        });

        modelBuilder.Entity<UserBackupCodeSet>(builder =>
        {
            builder.ToTable("user_backup_codes", "auth");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.CodesJson).HasColumnType(JsonbColumnType).IsRequired().IsConcurrencyToken();
            builder.Property(entity => entity.GeneratedAtUtc).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => entity.UserId)
                .IsUnique()
                .HasDatabaseName("ix_user_backup_codes_user_id");
        });

        modelBuilder.Entity<UserWebAuthnCredential>(builder =>
        {
            builder.ToTable("user_webauthn_credentials", "auth");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.CredentialId).HasColumnType(ByteaColumnType).IsRequired();
            builder.Property(entity => entity.PublicKey).HasColumnType(ByteaColumnType).IsRequired();
            builder.Property(entity => entity.SignCount).IsRequired();
            builder.Property(entity => entity.AaGuid);
            builder.Property(entity => entity.TransportsJson).HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(entity => entity.FriendlyName).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.AttestationFormat).HasMaxLength(50).IsRequired();
            builder.Property(entity => entity.UserVerified).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.LastUsedAtUtc);
            builder.Property(entity => entity.RevokedAtUtc);
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => entity.CredentialId)
                .IsUnique()
                .HasDatabaseName("ix_user_webauthn_credentials_credential_id");
            builder.HasIndex(entity => new { entity.UserId, entity.RevokedAtUtc })
                .HasDatabaseName("ix_user_webauthn_credentials_user_id_revoked_at_utc");
        });

        modelBuilder.Entity<UserSession>(builder =>
        {
            builder.ToTable("user_sessions", "auth");
            builder.HasKey(entity => entity.Key);
            builder.Property(entity => entity.UserName).HasMaxLength(100);
            builder.HasOne<User>()
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => entity.UserId);
            builder.HasIndex(entity => entity.ExpiresAt);
        });

        modelBuilder.Entity<OneTimeToken>(builder =>
        {
            builder.ToTable("one_time_tokens", "auth");
            builder.IsUnlogged();
            builder.HasKey(entity => new { entity.KeyHash, entity.Purpose });
            builder.Property(entity => entity.Payload).HasColumnType(ByteaColumnType);
            builder.HasIndex(entity => entity.ExpiresAt);
        });
    }

    private static void ConfigureDashboardSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserDashboard>(builder =>
        {
            builder.ToTable("user_dashboards", "dashboard");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.DefinitionJson).HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(entity => entity.SortOrder).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
            builder.HasIndex(entity => entity.UserId);
        });

        modelBuilder.Entity<SharedDashboard>(builder =>
        {
            builder.ToTable("shared_dashboards", "dashboard");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.DefinitionJson).HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(entity => entity.IsDefault).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
        });

        modelBuilder.Entity<UserPinnedDashboard>(builder =>
        {
            builder.ToTable("user_pinned_dashboards", "dashboard");
            builder.HasKey(entity => new { entity.UserId, entity.SharedDashboardId });
            builder.Property(entity => entity.SortOrder).IsRequired();
            builder.HasOne<User>()
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasOne<SharedDashboard>()
                .WithMany()
                .HasForeignKey(entity => entity.SharedDashboardId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void ConfigureIntegrationSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PluginPool>(builder =>
        {
            builder.ToTable("plugin_pools", "integration", table => table.HasCheckConstraint(
                "ck_plugin_pools_application_token", "(application_id IS NULL) = (protected_token IS NULL)"));
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Id).HasColumnName("id").HasColumnType("text");
            builder.Property(entity => entity.Name).HasColumnName("name").HasColumnType("text").IsRequired();
            builder.Property(entity => entity.TokenHash).HasColumnName("token_hash").HasColumnType("text").IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).HasColumnName(CreatedAtUtcColumn).HasColumnType("timestamp with time zone");
            builder.Property(entity => entity.RequiredProcesses).HasColumnName("required_processes").HasColumnType("integer")
                .HasDefaultValue(PluginPool.DefaultRequiredProcesses).HasSentinel(-1);
            builder.Property(entity => entity.Replicas).HasColumnName("replicas").HasColumnType("integer")
                .HasDefaultValue(PluginPool.DefaultReplicas).HasSentinel(-1);
            builder.Property(entity => entity.IsDefault).HasColumnName("is_default").HasColumnType("boolean").HasDefaultValue(false);
            builder.HasIndex(entity => entity.IsDefault).IsUnique().HasFilter("is_default").HasDatabaseName("ux_plugin_pools_single_default");
            builder.Property(entity => entity.ApplicationId).HasColumnName("application_id").HasColumnType("uuid").IsConcurrencyToken();
            builder.Property(entity => entity.ProtectedToken).HasColumnName("protected_token").HasColumnType("text");
            builder.HasIndex(entity => entity.ApplicationId).IsUnique().HasDatabaseName("ux_plugin_pools_application_id");
        });

        modelBuilder.Entity<PluginPoolAssignment>(builder =>
        {
            builder.ToTable("plugin_pool_assignments", "integration");
            builder.HasKey(entity => entity.PluginTypeId);
            builder.Property(entity => entity.PluginTypeId).HasColumnName("plugin_type_id").HasColumnType("text");
            builder.Property(entity => entity.PoolId).HasColumnName("pool_id").HasColumnType("text").IsRequired().IsConcurrencyToken();
            builder.Property(entity => entity.AssignedAtUtc).HasColumnName("assigned_at_utc").HasColumnType("timestamp with time zone");
            builder.HasOne<PluginPool>()
                .WithMany()
                .HasForeignKey(entity => entity.PoolId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PluginInstance>(builder =>
        {
            builder.ToTable("plugin_instances", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.PluginTypeId).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.DisplayName).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.IsEnabled).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
            builder.Property(entity => entity.ConfigRevision).HasDefaultValue(0L);
            builder.Property(entity => entity.SignatureStatus)
                .IsRequired()
                .HasDefaultValue(SignatureStatus.Unknown)
                .HasConversion<int>();
            builder.Property(entity => entity.VerifyingPublicKeyMlDsa65)
                .HasMaxLength(TrustedSigningKey.PublicKeyBase64Length)
                .IsRequired(false);
            builder.Property(entity => entity.RequiresReauth)
                .IsRequired()
                .HasDefaultValue(false);
            builder.Property(entity => entity.IsNotificationSink)
                .HasColumnName("is_notification_sink")
                .IsRequired()
                .HasDefaultValue(false);
            builder.Property(entity => entity.SensitiveFieldNamesJson)
                .HasColumnName("sensitive_field_names_json")
                .HasColumnType("text")
                .IsRequired(false);
            builder.Property(entity => entity.DeletionHolder)
                .HasColumnName("deletion_holder")
                .HasMaxLength(64)
                .IsRequired(false);
            builder.Property(entity => entity.DeletingSinceUtc)
                .HasColumnName("deleting_since_utc")
                .IsRequired(false);
            builder.Property(entity => entity.DeletionCause)
                .HasColumnName("deletion_cause")
                .HasColumnType("text")
                .IsRequired(false);
        });

        modelBuilder.Entity<PluginGrant>(builder =>
        {
            builder.ToTable("plugin_grants", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.RepositoryId).IsRequired();
            builder.Property(entity => entity.PluginTypeId).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.GrantedCodesCsv)
                .HasColumnName("granted_codes_csv")
                .HasColumnType("text")
                .IsRequired();
            builder.Property(entity => entity.GrantedDeviceTypesCsv)
                .HasColumnName("granted_device_types_csv")
                .HasColumnType("text")
                .IsRequired();
            builder.Property(entity => entity.GrantedHostsCsv)
                .HasColumnName("granted_hosts_csv")
                .HasColumnType("text")
                .IsRequired();
            builder.Property(entity => entity.InstalledVersion)
                .HasColumnName("installed_version")
                .HasColumnType("text")
                .IsRequired(false);
            builder.Property(entity => entity.UpdateRestorePointJson)
                .HasColumnName("update_restore_point_json")
                .HasColumnType(JsonbColumnType)
                .IsRequired(false);

            var consentedProfileConverter = new ValueConverter<Reeve.Domain.Workloads.ConsentedDeploymentProfile?, string?>(
                model => model == null ? null : Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.SerializeProfile(model),
                column => Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.DeserializeProfile(column));
            var consentedProfileComparer = new ValueComparer<Reeve.Domain.Workloads.ConsentedDeploymentProfile?>(
                (a, b) => SerializeConsentedProfile(a) == SerializeConsentedProfile(b),
                v => v == null ? 0 : SerializeConsentedProfile(v).GetHashCode(StringComparison.Ordinal),
                v => v == null ? null : Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.DeserializeProfile(
                    Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.SerializeProfile(v)));
            builder.Property(entity => entity.ConsentedProfile)
                .HasColumnName("consented_profile_json")
                .HasColumnType(JsonbColumnType)
                .HasConversion(consentedProfileConverter)
                .Metadata.SetValueComparer(consentedProfileComparer);
            builder.Property(entity => entity.ConsentedProfile).IsRequired(false);

            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
            builder.HasIndex(entity => new { entity.RepositoryId, entity.PluginTypeId }).IsUnique();
        });

        modelBuilder.Entity<PluginInstallation>(builder =>
        {
            builder.ToTable("plugin_installations", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.RepositoryId).IsRequired();
            builder.Property(entity => entity.PluginTypeId).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.InstalledVersion).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.InstalledByUserId).IsRequired();
            builder.Property(entity => entity.InstalledUtc).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
            builder.Property(entity => entity.SignatureStatus)
                .IsRequired()
                .HasDefaultValue(SignatureStatus.Unknown)
                .HasConversion<int>();
            builder.Property(entity => entity.VerifyingPublicKeyMlDsa65)
                .HasMaxLength(TrustedSigningKey.PublicKeyBase64Length)
                .IsRequired(false);
            builder.Property(entity => entity.StagedSignatureVersion)
                .HasMaxLength(100)
                .IsRequired(false);
            builder.Property(entity => entity.StagedSignatureStatus)
                .IsRequired()
                .HasDefaultValue(SignatureStatus.Unknown)
                .HasConversion<int>();
            builder.Property(entity => entity.StagedVerifyingPublicKeyMlDsa65)
                .HasMaxLength(TrustedSigningKey.PublicKeyBase64Length)
                .IsRequired(false);

            builder.Property(entity => entity.ArtifactSha256)
                .HasMaxLength(64)
                .IsRequired(false);
            builder.Property(entity => entity.ArtifactManifestJson)
                .IsRequired(false);
            builder.HasIndex(entity => new { entity.RepositoryId, entity.PluginTypeId }).IsUnique();
        });

        modelBuilder.Entity<PluginUninstallTombstone>(builder =>
        {
            builder.ToTable("plugin_uninstall_tombstones", "core");
            builder.HasKey(entity => entity.TypeId);
            builder.Property(entity => entity.TypeId).HasColumnName("type_id").HasColumnType("text");
            builder.Property(entity => entity.UninstalledUtc)
                .HasColumnName("uninstalled_utc")
                .HasColumnType("timestamp with time zone")
                .HasDefaultValueSql("now()")
                .ValueGeneratedOnAdd();
        });

        modelBuilder.Entity<OAuthClientTokenRecord>(builder =>
        {
            builder.ToTable("oauth_client_tokens", IntegrationSchema);
            builder.HasKey(entity => entity.PluginInstanceId);
            builder.Property(entity => entity.PluginInstanceId).HasColumnName(PluginInstanceIdColumn);
            builder.Property(entity => entity.AccessTokenEncrypted)
                .HasColumnName("access_token_encrypted")
                .IsRequired();
            builder.Property(entity => entity.RefreshTokenEncrypted)
                .HasColumnName("refresh_token_encrypted")
                .IsRequired(false);
            builder.Property(entity => entity.ExpiresAt)
                .HasColumnName("expires_at")
                .IsRequired();
            builder.Property(entity => entity.ScopeSpaceSeparated)
                .HasColumnName("scope_space_separated")
                .HasMaxLength(2000)
                .IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc)
                .HasColumnName("updated_at_utc")
                .IsRequired();
            builder.HasOne<PluginInstance>()
                .WithOne()
                .HasForeignKey<OAuthClientTokenRecord>(entity => entity.PluginInstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PluginRollTurn>(builder =>
        {
            builder.ToTable("plugin_roll_turns", IntegrationSchema);
            builder.HasKey(entity => entity.PluginTypeId);
            builder.Property(entity => entity.PluginTypeId).HasColumnName("plugin_type_id").HasMaxLength(100);
            builder.Property(entity => entity.IntentId).HasColumnName("intent_id").IsRequired();
            builder.Property(entity => entity.TurnId).HasColumnName("turn_id").IsRequired();
            builder.Property(entity => entity.ReplicaId).HasColumnName("replica_id").HasMaxLength(100);
            builder.Property(entity => entity.TargetVersion).HasColumnName("target_version").HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.ClaimedAtUtc).HasColumnName("claimed_at_utc");
            builder.Property(entity => entity.ExpiresAtUtc).HasColumnName("expires_at_utc");
            builder.Property(entity => entity.ReleasedAtUtc).HasColumnName("released_at_utc");
            builder.Property(entity => entity.Outcome).HasColumnName("outcome").HasMaxLength(20);
            builder.Property(entity => entity.OutcomeReason).HasColumnName("outcome_reason");
            builder.Property(entity => entity.HaltedAtUtc).HasColumnName("halted_at_utc");
            builder.Property(entity => entity.HaltedReason).HasColumnName("halted_reason");
            builder.Property(entity => entity.HaltedReplicaId).HasColumnName("halted_replica_id").HasMaxLength(100);
            builder.Property(entity => entity.HaltId).HasColumnName("halt_id");
            builder.Property(entity => entity.HaltedFaults).HasColumnName("halted_faults").HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.Acknowledged)
                .HasColumnName("acknowledged")
                .HasColumnType(JsonbColumnType)
                .HasDefaultValueSql("'{}'::jsonb")
                .IsRequired();
            builder.Property(entity => entity.InterruptedTurns)
                .HasColumnName("interrupted_turns")
                .HasDefaultValue(0)
                .IsRequired();
            builder.Property(entity => entity.RetriedAtUtc).HasColumnName("retried_at_utc");
            builder.Property(entity => entity.RetriedBy).HasColumnName("retried_by").HasMaxLength(200);
            builder.Property(entity => entity.GivenUpAtUtc).HasColumnName("given_up_at_utc");
            builder.Property(entity => entity.GivenUpBy).HasColumnName("given_up_by").HasMaxLength(200);
        });

        modelBuilder.Entity<IntegrationStatus>(builder =>
        {
            builder.ToTable("integration_statuses", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Kind).IsRequired(false);
            builder.Property(entity => entity.PluginInstanceId).HasColumnName(PluginInstanceIdColumn);
            builder.Property(entity => entity.Message).HasMaxLength(500);
            builder.HasOne<PluginInstance>()
                .WithMany()
                .HasForeignKey(entity => entity.PluginInstanceId)
                .OnDelete(DeleteBehavior.SetNull);
            builder.HasIndex(entity => entity.Kind)
                .IsUnique()
                .HasFilter("\"Kind\" IS NOT NULL");
            builder.HasIndex(entity => entity.PluginInstanceId)
                .IsUnique()
                .HasFilter("plugin_instance_id IS NOT NULL");
        });

        modelBuilder.Entity<AuditEntry>(builder =>
        {
            builder.ToTable("audit_entries", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.EventType).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.Scope).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.Description).HasMaxLength(500).IsRequired();
            builder.Property(entity => entity.MetadataJson).HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.HasIndex(entity => entity.CreatedAtUtc);
            builder.HasIndex(entity => entity.UserId);
            builder.HasIndex(entity => new { entity.CreatedAtUtc, entity.EventType })
                .IsDescending(true, false)
                .HasDatabaseName("idx_audit_entries_created_at_desc_event_type");
        });

        modelBuilder.Entity<DeviceCloudExposure>(builder =>
        {
            builder.ToTable("device_cloud_exposure", IntegrationSchema);
            builder.HasKey(entity => entity.LogicalDeviceId);
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.PluginInstanceId).HasColumnName(PluginInstanceIdColumn);
            builder.Property(entity => entity.MetadataJson).HasColumnName("metadata_json").HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.UpdatedAtUtc).HasColumnName("updated_at_utc").IsRequired();
            builder.HasOne(entity => entity.LogicalDevice)
                .WithOne()
                .HasForeignKey<DeviceCloudExposure>(entity => entity.LogicalDeviceId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasOne<PluginInstance>()
                .WithMany()
                .HasForeignKey(entity => entity.PluginInstanceId)
                .OnDelete(DeleteBehavior.Restrict);
            builder.HasIndex(entity => entity.PluginInstanceId);
        });

        modelBuilder.Entity<SceneBridgeExposure>(builder =>
        {
            builder.ToTable("scene_bridge_exposure", IntegrationSchema);
            builder.HasKey(entity => entity.SceneId);
            builder.Property(entity => entity.SceneId).HasColumnName("scene_id");
            builder.Property(entity => entity.IsExposed).HasColumnName("is_exposed").IsRequired();
            builder.HasOne(entity => entity.Scene)
                .WithOne()
                .HasForeignKey<SceneBridgeExposure>(entity => entity.SceneId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<IntegrationSetting>(builder =>
        {
            builder.ToTable("integration_settings", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.IntegrationKey).HasMaxLength(IntegrationSetting.MaxKeyLength).IsRequired();
            builder.Property(entity => entity.SettingKey).HasMaxLength(IntegrationSetting.MaxKeyLength).IsRequired();
            builder.Property(entity => entity.ValueJson).HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
            builder.HasIndex(entity => new { entity.IntegrationKey, entity.SettingKey }).IsUnique();
        });
    }

    private static void ConfigureEgressSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<EgressAllowlistEntry>(builder =>
        {
            builder.ToTable("egress_allowlist_entry", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Id).HasColumnName("id");
            builder.Property(entity => entity.Kind).HasColumnName("kind").HasConversion<int>().IsRequired();
            builder.Property(entity => entity.Pattern).HasColumnName("pattern").HasMaxLength(512).IsRequired();
            builder.Property(entity => entity.Enabled).HasColumnName("enabled").IsRequired();
            builder.Property(entity => entity.Note).HasColumnName("note").HasMaxLength(1000);
            builder.Property(entity => entity.CreatedByUserId).HasColumnName("created_by_user_id");
            builder.Property(entity => entity.CreatedAtUtc).HasColumnName(CreatedAtUtcColumn).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).HasColumnName("updated_at_utc").IsRequired();
            builder.HasIndex(entity => new { entity.Kind, entity.Pattern })
                .IsUnique()
                .HasDatabaseName("ix_egress_allowlist_entry_kind_pattern");
        });

        modelBuilder.Entity<BlockedEgressEvent>(builder =>
        {
            builder.ToTable("blocked_egress_event", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Id).HasColumnName("id");
            builder.Property(entity => entity.Host).HasColumnName("host").HasMaxLength(255).IsRequired();
            builder.Property(entity => entity.Port).HasColumnName("port");
            builder.Property(entity => entity.Scheme).HasColumnName("scheme").HasMaxLength(16);
            builder.Property(entity => entity.ResolvedIp).HasColumnName("resolved_ip").HasMaxLength(64);
            builder.Property(entity => entity.Reason).HasColumnName("reason").HasMaxLength(64).IsRequired();
            builder.Property(entity => entity.Subsystem).HasColumnName("subsystem").HasMaxLength(64).IsRequired();
            builder.Property(entity => entity.PluginTypeId).HasColumnName("plugin_type_id").HasMaxLength(256);
            builder.Property(entity => entity.PluginInstanceId).HasColumnName(PluginInstanceIdColumn);
            builder.Property(entity => entity.WorkflowExecutionId).HasColumnName("workflow_execution_id");
            builder.Property(entity => entity.ActorUserId).HasColumnName("actor_user_id");
            builder.Property(entity => entity.FirstSeenUtc).HasColumnName("first_seen_utc").IsRequired();
            builder.Property(entity => entity.LastSeenUtc).HasColumnName("last_seen_utc").IsRequired();
            builder.Property(entity => entity.OccurrenceCount).HasColumnName("occurrence_count").IsRequired();
            builder.HasIndex(entity => entity.LastSeenUtc)
                .IsDescending()
                .HasDatabaseName("ix_blocked_egress_event_last_seen_utc");
            builder.HasIndex(entity => entity.Host)
                .HasDatabaseName("ix_blocked_egress_event_host");
            builder.HasIndex(entity => entity.Reason)
                .HasDatabaseName("ix_blocked_egress_event_reason");
        });
    }

    private static void ConfigureAutomationSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AutomationFolder>(builder =>
        {
            builder.ToTable("automation_folders", AutomationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Icon).HasMaxLength(64);
            builder.Property(entity => entity.Color).HasMaxLength(64);
            builder.Property(entity => entity.CreatedByUserId).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
            builder.HasOne<User>()
                .WithMany()
                .HasForeignKey(entity => entity.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkflowEnabledState>(builder =>
        {
            builder.ToTable("workflow_enabled_states", AutomationSchema);
            builder.HasKey(entity => entity.WorkflowId);
            builder.Property(entity => entity.WorkflowId).HasColumnName("workflow_id");
            builder.Property(entity => entity.IsEnabled).HasColumnName("is_enabled").IsRequired();
        });

        modelBuilder.Entity<Automation>(builder =>
        {
            builder.ToTable("automations", AutomationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Description).HasMaxLength(1000);
            builder.Property(entity => entity.IsEnabled).IsRequired();
            builder.Property(entity => entity.ModelDisabledAtUtc);
            builder.Property(entity => entity.DisabledReason).HasMaxLength(128);
            builder.Property(entity => entity.DisabledDetail).HasMaxLength(1024);
            builder.Property(entity => entity.EnabledBeforeModelDisable);
            builder.Property(entity => entity.InputsBaselineJson);
            builder.Property(entity => entity.ModelResumeEligible).HasDefaultValue(false);
            builder.Property(entity => entity.IsDebugMode).IsRequired();
            builder.Property(entity => entity.TriggerMatchMode)
                .HasConversion<string>()
                .HasMaxLength(16)
                .HasDefaultValue(AutomationTriggerMatchMode.Any)
                .IsRequired();
            builder.Property(entity => entity.CreatedByUserId).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
            builder.HasIndex(entity => entity.WorkflowId);
            builder.HasOne(entity => entity.Folder)
                .WithMany()
                .HasForeignKey(entity => entity.FolderId)
                .OnDelete(DeleteBehavior.SetNull);
            builder.HasOne<User>()
                .WithMany()
                .HasForeignKey(entity => entity.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AutomationTrigger>(builder =>
        {
            builder.ToTable("automation_triggers", AutomationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.TriggerTypeId).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.ConfigurationJson).HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(entity => entity.IsEnabled).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.HasOne(entity => entity.Automation)
                .WithMany(entity => entity.Triggers)
                .HasForeignKey(entity => entity.AutomationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TriggerMark>(builder =>
        {
            builder.ToTable("trigger_marks", "automations");
            builder.HasKey(entity => new { entity.TriggerId, entity.Subject });
            builder.Property(entity => entity.TriggerId).HasColumnName("trigger_id");
            builder.Property(entity => entity.Subject).HasColumnName("subject").HasMaxLength(TriggerMark.SubjectMaxLength);
            builder.Property(entity => entity.AtUtc).HasColumnName("at_utc");
            builder.HasOne<AutomationTrigger>()
                .WithMany()
                .HasForeignKey(entity => entity.TriggerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WebhookInvocation>(builder =>
        {
            builder.ToTable("webhook_invocations", "automations");
            builder.HasKey(entity => new { entity.Timestamp, entity.Id });
            builder.Property(entity => entity.WebhookId).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.Timestamp).IsRequired();
            builder.Property(entity => entity.HeadersJson).HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.BodyJson).HasColumnType("text");
            builder.Property(entity => entity.SourceIp).HasMaxLength(45);
            builder.Property(entity => entity.StatusCode).IsRequired();
            builder.HasIndex(entity => new { entity.WebhookId, entity.Timestamp }).IsDescending(false, true);
            builder.IsHypertable(entity => entity.Timestamp)
                .WithMigrateData(true);
        });
    }

    private static void ConfigureScenesSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Scene>(builder =>
        {
            builder.ToTable("scenes", AutomationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Description).HasMaxLength(1000);
            builder.Property(entity => entity.Icon).HasMaxLength(64);
            builder.Property(entity => entity.Color).HasMaxLength(64);
            builder.Property(entity => entity.IsEnabled).IsRequired();
            builder.Property(entity => entity.BypassExecutorPermissions).IsRequired().HasDefaultValue(false);
            builder.Property(entity => entity.LastActivatedAtUtc);
            builder.Property(entity => entity.CreatedByUserId).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
            builder.Ignore(entity => entity.OrderedDeviceActions);
            builder.HasOne<User>()
                .WithMany()
                .HasForeignKey(entity => entity.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
            builder.HasIndex(entity => entity.Name).IsUnique();
        });

        modelBuilder.Entity<SceneDeviceAction>(builder =>
        {
            builder.ToTable("scene_device_actions", AutomationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.CapabilityKey).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.TargetValueJson).HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.Position).HasDefaultValue(0).IsRequired();
            builder.HasOne(entity => entity.Scene)
                .WithMany(entity => entity.DeviceActions)
                .HasForeignKey(entity => entity.SceneId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => entity.LogicalDeviceId);
        });

    }

    private static void ConfigureBabyMonitorSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BabyMonitorProfile>(builder =>
        {
            builder.ToTable("baby_monitor_profiles", "core");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(BabyMonitorProfile.MaxNameLength).IsRequired();
            builder.HasIndex(entity => entity.Name).IsUnique();
            builder.PrimitiveCollection(entity => entity.SoundClasses).HasColumnType("text[]").IsRequired();
            builder.Property(entity => entity.SoundSensitivity).HasConversion<string>().HasMaxLength(16).IsRequired();
            builder.Property(entity => entity.Version).IsConcurrencyToken().IsRequired();
            builder.HasOne<LogicalDevice>()
                .WithMany()
                .HasForeignKey(entity => entity.CameraDeviceId)
                .OnDelete(DeleteBehavior.SetNull);
            builder.HasMany(entity => entity.Members)
                .WithOne()
                .HasForeignKey(member => member.ProfileId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.Navigation(entity => entity.Members).UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        modelBuilder.Entity<BabyMonitorProfileMember>(builder =>
        {
            builder.ToTable("baby_monitor_profile_members", "core");
            builder.HasKey(entity => new { entity.ProfileId, entity.UserId });
            builder.HasOne<User>()
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void ConfigureTelemetrySchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TelemetrySample>(builder =>
        {
            builder.ToTable("device_telemetry", TelemetrySchema);
            builder.HasKey(entity => new { entity.RecordedAtUtc, entity.Id });
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.RecordedAtUtc).IsRequired();
            builder.Property(entity => entity.MetricName).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.TextValue).HasMaxLength(500);
            builder.Property(entity => entity.Unit).HasMaxLength(32);
            builder.Property(entity => entity.Quality).HasMaxLength(50);
            builder.HasIndex(entity => new { entity.LogicalDeviceId, entity.MetricName, entity.RecordedAtUtc, entity.Id })
                .HasDatabaseName("IX_device_telemetry_device_metric_recorded_id");
            builder.IsHypertable(entity => entity.RecordedAtUtc)
                .WithMigrateData(true)
                .WithRetentionPolicy(dropAfter: "90 days");
        });

        modelBuilder.Entity<DeviceStateEvent>(builder =>
        {
            builder.ToTable("device_state_events", TelemetrySchema);
            builder.HasKey(entity => new { entity.OccurredAtUtc, entity.Id });
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.OccurredAtUtc).IsRequired();
            builder.Property(entity => entity.StateProperty).HasMaxLength(DeviceStateEvent.MaxStatePropertyLength).IsRequired();
            builder.Property(entity => entity.PreviousValue).HasMaxLength(DeviceStateEvent.MaxValueLength);
            builder.Property(entity => entity.NewValue).HasMaxLength(DeviceStateEvent.MaxValueLength);
            builder.Property(entity => entity.EventSource).HasMaxLength(100).IsRequired();
            builder.HasIndex(entity => new { entity.LogicalDeviceId, entity.OccurredAtUtc });
            builder.IsHypertable(entity => entity.OccurredAtUtc)
                .WithMigrateData(true)
                .WithRetentionPolicy(dropAfter: "90 days");
        });

        modelBuilder.Entity<DeviceEventLog>(builder =>
        {
            builder.ToTable("device_event_logs", TelemetrySchema);
            builder.HasKey(entity => new { entity.OccurredAtUtc, entity.Id });
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.OccurredAtUtc).IsRequired();
            builder.Property(entity => entity.EventType).HasMaxLength(64).IsRequired();
            builder.Property(entity => entity.ButtonIndex);
            builder.Property(entity => entity.ClickCount);
            builder.Property(entity => entity.SceneId).HasMaxLength(128);
            builder.Property(entity => entity.RawJson).HasMaxLength(2000);
            builder.Property(entity => entity.ObjectClass).HasMaxLength(64);
            builder.Property(entity => entity.Zone).HasMaxLength(128);
            builder.Property(entity => entity.Confidence);
            builder.Property(entity => entity.ChimeSound).HasMaxLength(128);
            builder.Property(entity => entity.EventId).HasMaxLength(128);

            builder.Property(entity => entity.Plate).HasMaxLength(DeviceEventLog.MaxPlateLength);
            builder.Property(entity => entity.PlateScore);

            builder.Property(entity => entity.SoundClass).HasMaxLength(64);
            builder.HasIndex(entity => new { entity.LogicalDeviceId, entity.OccurredAtUtc });
            builder.IsHypertable(entity => entity.OccurredAtUtc)
                .WithMigrateData(true)
                .WithRetentionPolicy(dropAfter: "90 days");
        });

        modelBuilder.Entity<MediaPlaneViewerNegotiation>(builder =>
        {
            builder.ToTable("media_plane_viewer_negotiations", TelemetrySchema, table =>
            {
                table.HasCheckConstraint(
                    "ck_media_plane_viewer_negotiations_viewer_network",
                    "viewer_network IN ('home', 'outside', 'unknown')");
                table.HasCheckConstraint(
                    "ck_media_plane_viewer_negotiations_result",
                    "result IN ('connected', 'fell-back', 'no-fallback', 'unreported')");
                table.HasCheckConstraint(
                    "ck_media_plane_viewer_negotiations_pair",
                    "pair IS NULL OR pair IN ('lan', 'public-port', 'stun', 'relay')");
            });
            builder.HasKey(entity => new { entity.StartedAt, entity.Id });
            builder.Property(entity => entity.Id).HasColumnName("id");
            builder.Property(entity => entity.StartedAt).HasColumnName("started_at").IsRequired();
            builder.Property(entity => entity.Answered).HasColumnName("answered");
            builder.Property(entity => entity.PlaneSrflx).HasColumnName("plane_srflx");
            builder.Property(entity => entity.PlanePublicHost).HasColumnName("plane_public_host");
            builder.Property(entity => entity.ViewerSrflx).HasColumnName("viewer_srflx");
            builder.Property(entity => entity.ViewerNetwork).HasColumnName("viewer_network").HasMaxLength(16).IsRequired();
            builder.Property(entity => entity.Result).HasColumnName("result").HasMaxLength(16).IsRequired();
            builder.Property(entity => entity.Pair).HasColumnName("pair").HasMaxLength(16);
            builder.Property(entity => entity.IceConnected).HasColumnName("ice_connected");
            builder.IsHypertable(entity => entity.StartedAt)
                .WithMigrateData(true)
                .WithRetentionPolicy(dropAfter: "62 days");
        });

        modelBuilder.Entity<IntegrationEventLog>(builder =>
        {
            builder.ToTable("integration_events", TelemetrySchema);
            builder.HasKey(entity => new { entity.OccurredAtUtc, entity.Id });
            builder.Property(entity => entity.OccurredAtUtc).IsRequired();
            builder.Property(entity => entity.Severity).HasMaxLength(32).IsRequired();
            builder.Property(entity => entity.EventCode).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.PayloadSummary).HasMaxLength(500);
            builder.Property(entity => entity.IntegrationKind).IsRequired(false);
            builder.Property(entity => entity.PluginInstanceId).HasColumnName(PluginInstanceIdColumn);
            builder.HasIndex(entity => new { entity.IntegrationKind, entity.OccurredAtUtc });
            builder.HasIndex(entity => new { entity.PluginInstanceId, entity.OccurredAtUtc });
            builder.IsHypertable(entity => entity.OccurredAtUtc)
                .WithMigrateData(true);
        });

        ConfigureTelemetryAggregates(modelBuilder);
    }

    private static void ConfigureTelemetryAggregates(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DeviceTelemetryHourlyRow>(builder =>
        {
            builder.HasNoKey();
            builder.ToView("device_telemetry_hourly", TelemetrySchema);
            builder.Property(entity => entity.LogicalDeviceId).HasColumnName(LogicalDeviceIdColumn);
            builder.Property(entity => entity.Bucket).HasColumnName("time_bucket");

            builder.IsContinuousAggregate<DeviceTelemetryHourlyRow>(
                    materializedViewName: "device_telemetry_hourly",
                    parentName: "device_telemetry",
                    timeBucketWidth: "1 hour",
                    timeBucketSourceColumn: nameof(TelemetrySample.RecordedAtUtc))
                .WithNoData(true)
                .MaterializedOnly(true)
                .CreateGroupIndexes(true)
                .AddGroupByColumn(LogicalDeviceIdColumn)
                .AddGroupByColumn(nameof(TelemetrySample.MetricName))
                .AddAggregateFunction(
                    nameof(DeviceTelemetryHourlyRow.Unit), nameof(TelemetrySample.Unit), EAggregateFunction.Max)
                .AddAggregateFunction(
                    nameof(DeviceTelemetryHourlyRow.Min), nameof(TelemetrySample.NumericValue), EAggregateFunction.Min)
                .AddAggregateFunction(
                    nameof(DeviceTelemetryHourlyRow.Avg), nameof(TelemetrySample.NumericValue), EAggregateFunction.Avg)
                .AddAggregateFunction(
                    nameof(DeviceTelemetryHourlyRow.Max), nameof(TelemetrySample.NumericValue), EAggregateFunction.Max)
                .AddAggregateFunction(
                    nameof(DeviceTelemetryHourlyRow.Sum), nameof(TelemetrySample.NumericValue), EAggregateFunction.Sum)
                .AddAggregateFunction(
                    nameof(DeviceTelemetryHourlyRow.Count), nameof(TelemetrySample.NumericValue), EAggregateFunction.Count)
                .Where("\"NumericValue\" IS NOT NULL")
                .WithRefreshPolicy(
                    startOffset: "7 days",
                    endOffset: "1 hour",
                    scheduleInterval: "30 minutes");
        });
    }

    private static void ConfigureDiscoverySchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DiscoveredCandidate>(builder =>
        {
            builder.ToTable("discovered_candidates", "discovery");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Type).HasMaxLength(64).IsRequired();
            builder.Property(entity => entity.Identifier).HasMaxLength(500).IsRequired();
            builder.Property(entity => entity.SuggestedPluginTypeId).HasMaxLength(200);
            builder.Property(entity => entity.FirstSeenUtc).IsRequired();
            builder.Property(entity => entity.LastSeenUtc).IsRequired();
            builder.Property(entity => entity.ExpiresAtUtc).IsRequired();

            builder.HasIndex(entity => new { entity.Type, entity.Identifier }).IsUnique();

            builder.HasIndex(entity => new { entity.Type, entity.DismissedAtUtc, entity.ExpiresAtUtc });

            builder.HasIndex(entity => entity.ExpiresAtUtc);
        });

        modelBuilder.Entity<NodeHardwareInventoryItem>(builder =>
        {
            builder.ToTable("node_hardware_inventory", "discovery");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.NodeName).HasMaxLength(253).IsRequired();
            builder.Property(entity => entity.DeviceKind).HasMaxLength(64).IsRequired();
            builder.Property(entity => entity.DevicePath).HasMaxLength(1024).IsRequired();
            builder.Property(entity => entity.Label).HasMaxLength(500);
            builder.Property(entity => entity.AttributesJson).HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.FirstSeenUtc).IsRequired();
            builder.Property(entity => entity.LastSeenUtc).IsRequired();

            builder.HasIndex(entity => new { entity.NodeName, entity.DevicePath }).IsUnique();

            builder.HasIndex(entity => entity.NodeName);
        });
    }

    private static void ConfigureResourceIndexSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TrustedSigningKey>(builder =>
        {
            builder.ToTable("trusted_signing_keys", IntegrationSchema);
            builder.HasKey(e => e.Id);
            builder.Property(e => e.PublicKeyMlDsa65).HasMaxLength(TrustedSigningKey.PublicKeyBase64Length).IsRequired();
            builder.Property(e => e.SignedByIdentifier).HasMaxLength(200);
            builder.Property(e => e.TrustedByUserId).IsRequired();
            builder.Property(e => e.TrustedAtUtc).IsRequired();
            builder.Property(e => e.Note).HasMaxLength(500);
            builder.Property(e => e.RevokedAtUtc);
            builder.Property(e => e.RevokedByUserId);
            builder.HasIndex(e => e.PublicKeyMlDsa65)
                .IsUnique()
                .HasFilter("\"RevokedAtUtc\" IS NULL");
            builder.HasIndex(e => e.RevokedAtUtc);
            builder.Ignore(e => e.IsActive);
        });

        modelBuilder.Entity<ResourceIndex>(builder =>
        {
            builder.ToTable("resource_indexes", IntegrationSchema);
            builder.HasKey(e => e.Id);
            builder.Property(e => e.Name).HasMaxLength(200).IsRequired();
            builder.Property(e => e.Url).HasMaxLength(1000).IsRequired();
            builder.Property(e => e.Branch).HasMaxLength(200).IsRequired();
            builder.Property(e => e.Priority).IsRequired();
            builder.Property(e => e.Enabled).IsRequired();
            builder.Property(e => e.ETag).HasMaxLength(200);
            builder.Property(e => e.LastSyncError).HasMaxLength(2000);
            builder.Property(e => e.CreatedByUserId).IsRequired();
            builder.Property(e => e.CreatedAtUtc).IsRequired();
            builder.HasIndex(e => e.Priority);
            builder.HasIndex(e => e.CredentialId);
            builder.Property(e => e.PublisherPublicKeyMlDsa65).HasMaxLength(TrustedSigningKey.PublicKeyBase64Length).IsRequired(false);
            builder.Property(e => e.PublisherSignedByIdentifier).HasMaxLength(IndexManifestLimits.PublisherSignedBy).IsRequired(false);
        });

        modelBuilder.Entity<ResourceIndexEntry>(builder =>
        {
            builder.ToTable("resource_index_entries", IntegrationSchema);
            builder.HasKey(e => e.Id);
            builder.Property(e => e.ResourceType).HasMaxLength(IndexManifestLimits.Type).IsRequired();
            builder.Property(e => e.ResourceId).HasMaxLength(IndexManifestLimits.Id).IsRequired();
            builder.Property(e => e.Source).HasMaxLength(IndexManifestLimits.Source);
            builder.Property(e => e.Repo).HasMaxLength(IndexManifestLimits.Repo);
            builder.Property(e => e.Ref).HasMaxLength(IndexManifestLimits.Ref);
            builder.Property(e => e.Version).HasMaxLength(IndexManifestLimits.Version);
            builder.Property(e => e.Digest).HasMaxLength(IndexManifestLimits.Digest);
            builder.Property(e => e.Reason).HasMaxLength(IndexManifestLimits.Reason);
            builder.Property(e => e.FetchedAtUtc).IsRequired();
            builder.HasOne(e => e.Index)
                .WithMany()
                .HasForeignKey(e => e.IndexId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(e => new { e.IndexId, e.ResourceType, e.ResourceId }).IsUnique();
            builder.HasIndex(e => new { e.ResourceType, e.ResourceId });
        });
    }

    private static void ConfigureRepositoryCredentialsSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RepositoryCredential>(builder =>
        {
            builder.ToTable("repository_credentials", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Host).HasMaxLength(253).IsRequired();
            builder.Property(entity => entity.Label).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.EncryptedToken).IsRequired();
            builder.Property(entity => entity.CreatedByUserId).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.HasIndex(entity => entity.Host);
        });
    }

    private static void ConfigurePluginRepositoriesSchema(ModelBuilder modelBuilder, bool supportsTsVector)
    {
        modelBuilder.Entity<PluginRepository>(builder =>
        {
            builder.ToTable("plugin_repositories", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Slug).HasMaxLength(IndexManifestLimits.PluginRepositorySlug).IsRequired();
            builder.Property(entity => entity.DisplayName).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Description).HasMaxLength(1000);
            builder.Property(entity => entity.IsEnabled).IsRequired();
            builder.Property(entity => entity.Provider).IsRequired().HasConversion<int>();
            builder.Property(entity => entity.LastSyncError).HasMaxLength(2000);
            builder.Property(entity => entity.CreatedByUserId).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.HasIndex(entity => entity.Slug).IsUnique();
            builder.HasIndex(entity => entity.IsEnabled);
            builder.HasIndex(entity => entity.CredentialId);
            builder.Property(entity => entity.OwnerIndexId).IsRequired(false);
            builder.HasIndex(entity => entity.OwnerIndexId);
            builder.Property(entity => entity.OwnerIndexAdopted).IsRequired().HasDefaultValue(false);
            builder.Property(entity => entity.PublicKeyMlDsa65).HasMaxLength(TrustedSigningKey.PublicKeyBase64Length).IsRequired(false);
            builder.Property(entity => entity.SignedByIdentifier).HasMaxLength(200).IsRequired(false);
            builder.Property(entity => entity.ProposedPublicKeyMlDsa65).HasMaxLength(TrustedSigningKey.PublicKeyBase64Length).IsRequired(false);
            builder.Property(entity => entity.ProposedSignedByIdentifier).HasMaxLength(200).IsRequired(false);
            builder.Property(entity => entity.ProposedByIndexId).IsRequired(false);
            builder.Property(entity => entity.ProposedAtUtc).IsRequired(false);
            builder.Ignore(entity => entity.SigningKeyState);
        });

        modelBuilder.Entity<PluginRepositoryRelease>(builder =>
        {
            builder.ToTable("plugin_repository_releases", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Version).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.ReleasedAtUtc).IsRequired();
            builder.Property(entity => entity.ManifestJson).HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(entity => entity.AssetDownloadUrl).HasMaxLength(1000).IsRequired();
            builder.Property(entity => entity.Sha256).HasMaxLength(64).IsRequired();
            builder.Property(entity => entity.IsYanked).IsRequired();
            builder.Property(entity => entity.YankedForAllVersions).HasDefaultValue(false);
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();

            if (supportsTsVector)
            {
                builder.Property<NpgsqlTsVector>("manifest_search_vector")
                    .HasColumnType("tsvector")
                    .HasComputedColumnSql(
                        """
                        to_tsvector(
                            'english',
                            COALESCE("ManifestJson"->>'displayName', '') || ' ' ||
                            COALESCE("ManifestJson"->>'description', '') || ' ' ||
                            COALESCE("ManifestJson"->>'author', '') || ' ' ||
                            COALESCE("ManifestJson"->>'pluginTypeId', '')
                        )
                        """,
                        stored: true);
                builder.HasIndex("manifest_search_vector")
                    .HasMethod("gin")
                    .HasDatabaseName("ix_plugin_repository_releases_manifest_search_vector");
            }

            builder.HasOne(entity => entity.Repository)
                .WithMany()
                .HasForeignKey(entity => entity.RepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.RepositoryId, entity.Version }).IsUnique();
        });

        modelBuilder.Entity<PluginInstallCount>(builder =>
        {
            builder.ToTable("plugin_install_counts", IntegrationSchema);
            builder.HasKey(entity => new { entity.RepositoryId, entity.Version });
            builder.Property(entity => entity.Version).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.Count).IsRequired().HasDefaultValue(0);
            builder.HasOne<PluginRepository>()
                .WithMany()
                .HasForeignKey(entity => entity.RepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        ConfigureMarketplaceAutoUpdate(modelBuilder);
    }

    private static void ConfigureMarketplaceAutoUpdate(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PluginAutoUpdateSubscription>(builder =>
        {
            builder.ToTable("plugin_auto_update_subscriptions", IntegrationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.PluginTypeId).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.RepositoryId).IsRequired();
            builder.Property(entity => entity.BaselineVersion).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.Mode).HasConversion<int>().IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.LastCheckedUtc);
            builder.Property(entity => entity.LastAppliedVersion).HasMaxLength(100);
            builder.Property(entity => entity.PendingApprovalVersion).HasMaxLength(100);
            builder.Property(entity => entity.PendingApprovalAnomaliesJson).HasColumnType(JsonbColumnType);
            builder.Property(entity => entity.PendingApprovalDetectedUtc);
            builder.Property(entity => entity.AutoUpdateAttemptVersion).HasMaxLength(100);
            builder.Property(entity => entity.AutoUpdateAttempts).HasDefaultValue(0).IsRequired();
            builder.Property(entity => entity.AutoUpdateAttemptStartedUtc);
            builder.HasIndex(entity => entity.PluginTypeId).IsUnique();
            builder.HasIndex(entity => entity.RepositoryId);
            builder.HasOne<PluginRepository>()
                .WithMany()
                .HasForeignKey(entity => entity.RepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void ConfigureHelpersSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Helper>(builder =>
        {
            builder.ToTable("helpers", AutomationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Type).HasConversion<int>().IsRequired();
            builder.Property(entity => entity.Name).HasMaxLength(64).IsRequired();
            builder.Property(entity => entity.DisplayName).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.ValueJson).HasColumnType("text").IsRequired();
            builder.Property(entity => entity.ConfigJson).HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(entity => entity.AttachedToLogicalDeviceId);
            builder.Property(entity => entity.CreatedByUserId).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).IsRequired();
            builder.Property(entity => entity.ExpressionBody).HasColumnType("text");
            builder.Property(entity => entity.ResultType).HasMaxLength(64);
            builder.Property(entity => entity.EvaluationDebounceMs).IsRequired();

            builder.Property(entity => entity.LastEvaluationStatus)
                .HasConversion<int>()
                .IsRequired()
                .HasDefaultValue(HelperEvaluationStatus.Unknown);
            builder.Property(entity => entity.LastEvaluationDetail).HasColumnType("text");
            builder.Property(entity => entity.LastEvaluationStatusChangedAtUtc);

            builder.HasOne(entity => entity.AttachedToLogicalDevice)
                .WithMany()
                .HasForeignKey(entity => entity.AttachedToLogicalDeviceId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasOne<User>()
                .WithMany()
                .HasForeignKey(entity => entity.CreatedByUserId)
                .OnDelete(DeleteBehavior.Restrict);

            builder.HasIndex(entity => new { entity.AttachedToLogicalDeviceId, entity.Name })
                .IsUnique()
                .HasDatabaseName("IX_helpers_scope_name_attached")
                .HasFilter("\"AttachedToLogicalDeviceId\" IS NOT NULL");

            builder.HasIndex(entity => entity.Name)
                .IsUnique()
                .HasDatabaseName("IX_helpers_scope_name_standalone")
                .HasFilter("\"AttachedToLogicalDeviceId\" IS NULL");
        });

        modelBuilder.Entity<HelperExpressionDependency>(builder =>
        {
            builder.ToTable("helper_expression_dependencies", AutomationSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.HelperId).IsRequired();
            builder.Property(entity => entity.DependencyKey).HasMaxLength(256).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).IsRequired();

            builder.HasOne(entity => entity.Helper)
                .WithMany()
                .HasForeignKey(entity => entity.HelperId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasIndex(entity => entity.DependencyKey)
                .HasDatabaseName("IX_helper_expression_dependencies_key");
        });
    }

    private static void ConfigureObjectStorageSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ObjectStorageEntity>(builder =>
        {
            builder.ToTable("object_storage", "core");
            builder.HasKey(entity => new { entity.Namespace, entity.Key });

            builder.Property(entity => entity.Namespace)
                .HasColumnName("namespace")
                .IsRequired();
            builder.Property(entity => entity.Key)
                .HasColumnName("key")
                .IsRequired();
            builder.Property(entity => entity.Data)
                .HasColumnName("data")
                .HasColumnType(ByteaColumnType)
                .IsRequired();
            builder.Property(entity => entity.SizeBytes)
                .HasColumnName("size_bytes")
                .IsRequired();
            builder.Property(entity => entity.Sensitive)
                .HasColumnName("sensitive")
                .HasDefaultValue(false)
                .IsRequired();
            builder.Property(entity => entity.CreatedUtc)
                .HasColumnName("created_utc")
                .IsRequired();
            builder.Property(entity => entity.UpdatedUtc)
                .HasColumnName(UpdatedUtcColumn)
                .IsRequired();
        });
    }

    private static void ConfigureAppliedSnapshotSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotVersionEntity>(builder =>
        {
            builder.ToTable("applied_snapshot_versions", "core");
            builder.HasKey(entity => new { entity.Feature, entity.Version });

            builder.Property(entity => entity.Feature).HasColumnName("feature").HasMaxLength(64);
            builder.Property(entity => entity.Version).HasColumnName("version");
            builder.Property(entity => entity.Sha).HasColumnName("sha").HasMaxLength(64).IsRequired();
            builder.Property(entity => entity.Document).HasColumnName("document").HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(entity => entity.CreatedAtUtc).HasColumnName(CreatedAtUtcColumn).IsRequired();
            builder.Property(entity => entity.SupersededAtUtc).HasColumnName("superseded_at_utc").IsRequired(false);
            builder.HasIndex(entity => entity.SupersededAtUtc).HasDatabaseName("ix_applied_snapshot_versions_superseded_at_utc");
        });

        modelBuilder.Entity<Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotHeadEntity>(builder =>
        {
            builder.ToTable("applied_snapshot_heads", "core");
            builder.HasKey(entity => entity.Feature);

            builder.Property(entity => entity.Feature).HasColumnName("feature").HasMaxLength(64);
            builder.Property(entity => entity.ActiveVersion).HasColumnName("active_version").IsRequired(false);
            builder.Property(entity => entity.LastVersion).HasColumnName("last_version").HasDefaultValue(0).IsRequired();
            builder.Property(entity => entity.PendingSha).HasColumnName("pending_sha").HasMaxLength(64).IsRequired(false);
            builder.Property(entity => entity.PendingCode).HasColumnName("pending_code").HasMaxLength(64).IsRequired(false);
            builder.Property(entity => entity.PendingReason).HasColumnName("pending_reason").IsRequired(false);
            builder.Property(entity => entity.PendingSinceUtc).HasColumnName("pending_since_utc").IsRequired(false);
            builder.Property(entity => entity.EffectsDoneVersion).HasColumnName("effects_done_version").IsRequired(false);
            builder.Property(entity => entity.EffectsError).HasColumnName("effects_error").IsRequired(false);
            builder.Property(entity => entity.EffectsFailingSinceUtc).HasColumnName("effects_failing_since_utc").IsRequired(false);
            builder.Property(entity => entity.ReleasedBy).HasColumnName("released_by").HasMaxLength(253).IsRequired(false);
            builder.Property(entity => entity.ReleasedAtUtc).HasColumnName("released_at_utc").IsRequired(false);
        });
    }

    private static void ConfigureRuntimeSettingsSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RuntimeSettingsEntity>(builder =>
        {
            builder.ToTable("runtime_settings", "core");
            builder.HasKey(entity => new { entity.Category, entity.Key });

            builder.Property(entity => entity.Category)
                .HasColumnName("category")
                .IsRequired();
            builder.Property(entity => entity.Key)
                .HasColumnName("key")
                .IsRequired();
            builder.Property(entity => entity.Value)
                .HasColumnName("value")
                .HasColumnType(JsonbColumnType)
                .IsRequired();
            builder.Property(entity => entity.Sensitive)
                .HasColumnName("sensitive")
                .HasDefaultValue(false)
                .IsRequired();
            builder.Property(entity => entity.UpdatedUtc)
                .HasColumnName(UpdatedUtcColumn)
                .IsRequired();
            builder.Property(entity => entity.UpdatedBy)
                .HasColumnName("updated_by")
                .IsRequired(false);
        });
    }

    private static void ConfigureObjectStorageMigrationSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Reeve.Infrastructure.ObjectStorage.Providers.ObjectStorageProviderEntity>(builder =>
        {
            builder.ToTable("object_storage_providers", "core");
            builder.HasKey(entity => entity.Name);

            builder.Property(entity => entity.Name).HasColumnName("name").HasMaxLength(63);
            builder.Property(entity => entity.Kind).HasColumnName("kind").HasConversion<string>().HasMaxLength(16).IsRequired();
            builder.Property(entity => entity.Settings).HasColumnName("settings").HasColumnType(JsonbColumnType).IsRequired();
            builder.Property(entity => entity.SecretCiphertext).HasColumnName("secret_ciphertext").IsRequired(false);
            builder.Property(entity => entity.CreatedUtc).HasColumnName("created_utc").IsRequired();
            builder.Property(entity => entity.UpdatedUtc).HasColumnName(UpdatedUtcColumn).IsRequired();
        });

        modelBuilder.Entity<ObjectStorageMigrationEntity>(builder =>
        {
            builder.ToTable("object_storage_migration", "core");
            builder.HasKey(entity => entity.Id);

            builder.Property(entity => entity.Id).HasColumnName("id");
            builder.Property(entity => entity.Sequence).HasColumnName("sequence").UseIdentityByDefaultColumn();
            builder.Property(entity => entity.SourceBackend).HasColumnName("source_backend").IsRequired();
            builder.Property(entity => entity.TargetBackend).HasColumnName("target_backend").IsRequired();
            builder.Property(entity => entity.TargetConfig)
                .HasColumnName("target_config")
                .HasColumnType(JsonbColumnType)
                .IsRequired();
            builder.Property(entity => entity.Status).HasColumnName("status").IsRequired();
            builder.Property(entity => entity.TotalObjects).HasColumnName("total_objects").IsRequired(false);
            builder.Property(entity => entity.CopiedObjects)
                .HasColumnName("copied_objects")
                .HasDefaultValue(0L)
                .IsRequired();
            builder.Property(entity => entity.Error).HasColumnName("error").IsRequired(false);
            builder.Property(entity => entity.StartedUtc).HasColumnName("started_utc").IsRequired();
            builder.Property(entity => entity.CompletedUtc).HasColumnName("completed_utc").IsRequired(false);
        });

        modelBuilder.Entity<ObjectStorageMigrationObjectEntity>(builder =>
        {
            builder.ToTable("object_storage_migration_objects", "core");
            builder.HasKey(entity => new { entity.MigrationId, entity.Namespace, entity.Key });

            builder.Property(entity => entity.MigrationId).HasColumnName("migration_id");
            builder.Property(entity => entity.Namespace).HasColumnName("namespace").IsRequired();
            builder.Property(entity => entity.Key).HasColumnName("key").IsRequired();
            builder.Property(entity => entity.Sensitive)
                .HasColumnName("sensitive")
                .HasDefaultValue(false)
                .IsRequired();
            builder.Property(entity => entity.Size)
                .HasColumnName("size")
                .HasDefaultValue(0L)
                .IsRequired();
            builder.Property(entity => entity.Copied)
                .HasColumnName("copied")
                .HasDefaultValue(false)
                .IsRequired();

            builder.HasOne<ObjectStorageMigrationEntity>()
                .WithMany()
                .HasForeignKey(entity => entity.MigrationId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void SeedReferenceData(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Home>().HasData(new
        {
            Id = SeedIds.HomeId,
            Name = "Primary Home",
            RadiusMeters = 100.0,
            TimeZoneId = "Etc/UTC",
            CreatedAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
        });

        modelBuilder.Entity<Permission>().HasData(GetPermissionSeed());
        modelBuilder.Entity<Role>().HasData(GetRoleSeed());
        modelBuilder.Entity<RolePermission>().HasData(GetRolePermissionSeed());
        modelBuilder.Entity<PluginInstance>().HasData(new
        {
            Id = SeedIds.SystemPluginInstanceId,
            PluginTypeId = "system",
            DisplayName = "System",
            IsEnabled = true,
            CreatedAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            UpdatedAtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            SignatureStatus = SignatureStatus.Unknown,
            VerifyingPublicKeyMlDsa65 = (string?)null,
            RequiresReauth = false,
            IsNotificationSink = false,
            ConfigRevision = 0L
        });
        modelBuilder.Entity<IntegrationStatus>().HasData(
            new { Id = SeedIds.OidcIntegrationStatusId, Kind = (IntegrationKind?)IntegrationKind.Oidc, PluginInstanceId = (Guid?)null, HealthStatus = IntegrationHealthStatus.NotConfigured, LastSuccessfulCheckAtUtc = (DateTimeOffset?)null, Message = "Not configured" });
        modelBuilder.Entity<TrustedSigningKey>().HasData(new
        {
            Id = SeedIds.OfficialPublisherTrustedKeyId,
            PublicKeyMlDsa65 = SeedIds.OfficialPublisherPublicKeyMlDsa65,
            SignedByIdentifier = (string?)SeedIds.OfficialPublisherSignedBy,
            TrustedByUserId = SeedIds.HostBuildTrusterId,
            TrustedAtUtc = SeedIds.OfficialPublisherTrustedAtUtc,
            Note = (string?)"Official Reeve publisher, shipped with the host",
            RevokedAtUtc = (DateTimeOffset?)null,
            RevokedByUserId = (Guid?)null
        });
    }

    private static object[] GetPermissionSeed()
    {
        return
        [
            new { Id = SeedIds.PermissionRoomsViewId, Code = PermissionCodes.RoomsView, DisplayName = "View rooms", Description = "Allows viewing rooms.", IsSystem = true },
            new { Id = SeedIds.PermissionRoomsManageId, Code = PermissionCodes.RoomsManage, DisplayName = "Manage rooms", Description = "Allows creating, updating and deleting rooms.", IsSystem = true },
            new { Id = SeedIds.PermissionDevicesViewId, Code = PermissionCodes.DevicesView, DisplayName = "View devices", Description = "Allows viewing devices and their current state.", IsSystem = true },
            new { Id = SeedIds.PermissionDevicesControlId, Code = PermissionCodes.DevicesControl, DisplayName = "Control devices", Description = "Allows sending commands to devices.", IsSystem = true },
            new { Id = SeedIds.PermissionDevicesManageId, Code = PermissionCodes.DevicesManage, DisplayName = "Manage devices", Description = "Allows updating device metadata and assignments.", IsSystem = true },
            new { Id = SeedIds.PermissionUsersManageId, Code = PermissionCodes.UsersManage, DisplayName = "Manage users", Description = "Allows managing users.", IsSystem = true },
            new { Id = SeedIds.PermissionRolesManageId, Code = PermissionCodes.RolesManage, DisplayName = "Manage roles", Description = "Allows managing roles.", IsSystem = true },
            new { Id = SeedIds.PermissionPermissionsViewId, Code = PermissionCodes.PermissionsView, DisplayName = "View permissions", Description = "Allows viewing available permissions.", IsSystem = true },
            new { Id = SeedIds.PermissionIntegrationsManageId, Code = PermissionCodes.IntegrationsManage, DisplayName = "Manage integrations", Description = "Allows configuring integrations.", IsSystem = true },
            new { Id = SeedIds.PermissionIntegrationsReadId, Code = PermissionCodes.IntegrationsRead, DisplayName = "Browse marketplace", Description = "Allows browsing the plugin marketplace (read-only). Installing still requires Manage integrations.", IsSystem = true },
            new { Id = SeedIds.PermissionAuditViewId, Code = PermissionCodes.AuditView, DisplayName = "View audit log", Description = "Allows viewing audit entries.", IsSystem = true },
            new { Id = SeedIds.PermissionAutomationsManageId, Code = PermissionCodes.AutomationsManage, DisplayName = "Manage automations", Description = "Allows creating, editing, and managing automations and workflows.", IsSystem = true },
            new { Id = SeedIds.PermissionScenesManageId, Code = PermissionCodes.ScenesManage, DisplayName = "Manage scenes", Description = "Allows creating, editing, and managing scenes.", IsSystem = true },
            new { Id = SeedIds.PermissionHomeManageId, Code = PermissionCodes.HomeManage, DisplayName = "Manage home", Description = "Allows managing home metadata and location.", IsSystem = true },
            new { Id = SeedIds.PermissionUtilityViewId, Code = PermissionCodes.UtilityView, DisplayName = "View utility usage and costs", Description = "Allows viewing utility consumption and cost estimates.", IsSystem = true },
            new { Id = SeedIds.PermissionUtilityManageId, Code = PermissionCodes.UtilityManage, DisplayName = "Manage utility meters and tariffs", Description = "Allows managing utility meters, tariff plans, and cost formulas.", IsSystem = true },
            new { Id = SeedIds.PermissionDashboardsViewId, Code = PermissionCodes.DashboardsView, DisplayName = "View shared dashboards", Description = "Allows viewing shared dashboards and pinning them.", IsSystem = true },
            new { Id = SeedIds.PermissionDashboardsManageId, Code = PermissionCodes.DashboardsManage, DisplayName = "Manage shared dashboards", Description = "Allows publishing and managing shared dashboards.", IsSystem = true },
            new { Id = SeedIds.PermissionNotificationsSendId, Code = PermissionCodes.NotificationsSend, DisplayName = "Send notifications", Description = "Allows sending notifications from workflows and UI manually.", IsSystem = true },
            new { Id = SeedIds.PermissionBlueprintsRepositoriesManageId, Code = PermissionCodes.BlueprintsRepositoriesManage, DisplayName = "Manage blueprint repositories", Description = "Allows adding, removing, configuring, and syncing blueprint repositories.", IsSystem = true },
            new { Id = SeedIds.PermissionBlueprintsInstallId, Code = PermissionCodes.BlueprintsInstall, DisplayName = "Install blueprints", Description = "Allows browsing and installing workflow blueprints.", IsSystem = true },
            new { Id = new Guid("4b1e5692-7f78-43d8-a192-386058e5d6a2"), Code = PermissionCodes.WorkflowsVersionsRollback, DisplayName = "Rollback workflow versions", Description = "Allows rolling back workflows to previous versions.", IsSystem = true },
            new { Id = SeedIds.PermissionGeofencesManageId, Code = PermissionCodes.GeofencesManage, DisplayName = "Manage geofences", Description = "Allows viewing, creating, editing, and deleting geofences — the named places presence triggers fire on.", IsSystem = true },
            new { Id = SeedIds.PermissionGeofencesViewId, Code = PermissionCodes.GeofencesView, DisplayName = "View geofences", Description = "Allows seeing the household's geofences — the named places presence triggers fire on. Required to read them anywhere: the map, the dashboard map widget, and the geofence-trigger picker.", IsSystem = true }
        ];
    }

    private static object[] GetRoleSeed()
    {
        return
        [
            new { Id = SeedIds.AdministratorRoleId, Name = "Administrator", NormalizedName = "ADMINISTRATOR", Description = "Full household administration rights.", IsSystem = true },
            new { Id = SeedIds.HouseholdMemberRoleId, Name = "Household Member", NormalizedName = "HOUSEHOLD MEMBER", Description = "Default room and device access for household members.", IsSystem = false },
            new { Id = SeedIds.ReadOnlyViewerRoleId, Name = "Read-only Viewer", NormalizedName = "READ-ONLY VIEWER", Description = "Can view rooms, devices, and shared dashboards. No control permissions.", IsSystem = false },
            new { Id = SeedIds.FamilyMemberRoleId, Name = "Family Member", NormalizedName = "FAMILY MEMBER", Description = "Can view and control devices, use scenes, and view dashboards.", IsSystem = false },
            new { Id = SeedIds.PowerUserRoleId, Name = "Power User", NormalizedName = "POWER USER", Description = "Can manage automations, dashboards, and utilities in addition to Family Member permissions.", IsSystem = false },
            new { Id = SeedIds.GuestRoleId, Name = "Guest", NormalizedName = "GUEST", Description = "Limited access: can view and control specific devices. Typically used with time windows.", IsSystem = false }
        ];
    }

    private static object[] GetRolePermissionSeed()
    {
        var rows = new List<object>();
        var administratorPermissions = new[]
        {
            SeedIds.PermissionRoomsViewId,
            SeedIds.PermissionRoomsManageId,
            SeedIds.PermissionDevicesViewId,
            SeedIds.PermissionDevicesControlId,
            SeedIds.PermissionDevicesManageId,
            SeedIds.PermissionUsersManageId,
            SeedIds.PermissionRolesManageId,
            SeedIds.PermissionPermissionsViewId,
            SeedIds.PermissionIntegrationsManageId,
            SeedIds.PermissionIntegrationsReadId,
            SeedIds.PermissionAuditViewId,
            SeedIds.PermissionAutomationsManageId,
            SeedIds.PermissionScenesManageId,
            SeedIds.PermissionHomeManageId,
            SeedIds.PermissionUtilityViewId,
            SeedIds.PermissionUtilityManageId,
            SeedIds.PermissionDashboardsViewId,
            SeedIds.PermissionDashboardsManageId,
            SeedIds.PermissionNotificationsSendId,
            SeedIds.PermissionBlueprintsRepositoriesManageId,
            SeedIds.PermissionBlueprintsInstallId,
            new Guid("4b1e5692-7f78-43d8-a192-386058e5d6a2"),
            SeedIds.PermissionGeofencesManageId,
            SeedIds.PermissionGeofencesViewId
        };

        rows.AddRange(administratorPermissions.Select(permissionId => new { RoleId = SeedIds.AdministratorRoleId, PermissionId = permissionId }));

        rows.AddRange(new[]
        {
            new { RoleId = SeedIds.HouseholdMemberRoleId, PermissionId = SeedIds.PermissionRoomsViewId },
            new { RoleId = SeedIds.HouseholdMemberRoleId, PermissionId = SeedIds.PermissionDevicesViewId },
            new { RoleId = SeedIds.HouseholdMemberRoleId, PermissionId = SeedIds.PermissionDevicesControlId },
            new { RoleId = SeedIds.HouseholdMemberRoleId, PermissionId = SeedIds.PermissionUtilityViewId }
        });

        rows.AddRange(new[]
        {
            new { RoleId = SeedIds.ReadOnlyViewerRoleId, PermissionId = SeedIds.PermissionRoomsViewId },
            new { RoleId = SeedIds.ReadOnlyViewerRoleId, PermissionId = SeedIds.PermissionDevicesViewId },
            new { RoleId = SeedIds.ReadOnlyViewerRoleId, PermissionId = SeedIds.PermissionDashboardsViewId }
        });

        rows.AddRange(new[]
        {
            new { RoleId = SeedIds.FamilyMemberRoleId, PermissionId = SeedIds.PermissionRoomsViewId },
            new { RoleId = SeedIds.FamilyMemberRoleId, PermissionId = SeedIds.PermissionDevicesViewId },
            new { RoleId = SeedIds.FamilyMemberRoleId, PermissionId = SeedIds.PermissionDevicesControlId },
            new { RoleId = SeedIds.FamilyMemberRoleId, PermissionId = SeedIds.PermissionDashboardsViewId }
        });

        rows.AddRange(new[]
        {
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionRoomsViewId },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionDevicesViewId },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionDevicesControlId },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionScenesManageId },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionAutomationsManageId },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionDashboardsViewId },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionDashboardsManageId },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionUtilityViewId },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionUtilityManageId },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionBlueprintsInstallId },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = new Guid("4b1e5692-7f78-43d8-a192-386058e5d6a2") },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionGeofencesManageId },
            new { RoleId = SeedIds.PowerUserRoleId, PermissionId = SeedIds.PermissionGeofencesViewId }
        });

        rows.AddRange(new[]
        {
            new { RoleId = SeedIds.GuestRoleId, PermissionId = SeedIds.PermissionDevicesViewId },
            new { RoleId = SeedIds.GuestRoleId, PermissionId = SeedIds.PermissionDevicesControlId }
        });

        return rows.ToArray();
    }

    private static void ConfigureLocationSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Geofence>(builder =>
        {
            builder.ToTable("geofences", "core");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Latitude).IsRequired();
            builder.Property(entity => entity.Longitude).IsRequired();
            builder.Property(entity => entity.RadiusMeters).IsRequired();
            builder.Property(entity => entity.MinLatitude).IsRequired();
            builder.Property(entity => entity.MaxLatitude).IsRequired();
            builder.Property(entity => entity.MinLongitude).IsRequired();
            builder.Property(entity => entity.MaxLongitude).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => entity.UserId);
            builder.HasIndex(entity => new { entity.UserId, entity.MinLatitude, entity.MaxLatitude });
            builder.HasIndex(entity => new { entity.UserId, entity.MinLongitude, entity.MaxLongitude });
        });

        modelBuilder.Entity<UserLocation>(builder =>
        {
            builder.ToTable("user_locations", "core");
            builder.HasKey(entity => new { entity.RecordedAtUtc, entity.Id });
            builder.Property(entity => entity.Latitude).IsRequired();
            builder.Property(entity => entity.Longitude).IsRequired();
            builder.Property(entity => entity.RecordedAtUtc).IsRequired();
            builder.HasOne(entity => entity.User)
                .WithMany()
                .HasForeignKey(entity => entity.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasIndex(entity => new { entity.UserId, entity.RecordedAtUtc }).IsDescending(false, true);
            builder.HasIndex(entity => new { entity.UserId, entity.DeviceKind, entity.ReporterLabel, entity.RecordedAtUtc })
                .IsDescending(false, false, false, true);

            builder.IsHypertable(entity => entity.RecordedAtUtc)
                .WithRetentionPolicy(dropAfter: "30 days");
        });

        modelBuilder.Entity<UserPresenceDevice>(builder =>
        {
            builder.ToTable("user_presence_devices", "core");
            builder.HasKey(entity => entity.LogicalDeviceId);
            builder.Property(entity => entity.UserId).IsRequired();
            builder.Property(entity => entity.DeviceKind).IsRequired();
            builder.Property(entity => entity.ReporterLabel).HasMaxLength(200);
            builder.HasIndex(entity => entity.UserId);
            builder.HasIndex(entity => new { entity.UserId, entity.DeviceKind, entity.ReporterLabel })
                .IsUnique()
                .AreNullsDistinct(false);

            builder
                .HasOne<LogicalDevice>()
                .WithMany()
                .HasForeignKey(entity => entity.LogicalDeviceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserGeofenceSignal>(builder =>
        {
            builder.ToTable("user_geofence_signals", "core");
            builder.HasKey(entity => new { entity.UserId, entity.GeofenceId });
            builder.Property(entity => entity.IsInside).IsRequired();
            builder.Property(entity => entity.LastEmittedAtUtc).IsRequired();

            builder.Property<uint>("Version").IsRowVersion();
        });
    }

    private static void ConfigureUtilitySchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UtilityMeter>(builder =>
        {
            builder.ToTable("utility_meters", UtilitySchema);
            builder.HasKey(e => e.Id);
            builder.Property(e => e.Name).HasMaxLength(200).IsRequired();
            builder.Property(e => e.SourceProperty).HasMaxLength(100).IsRequired();
            builder.Property(e => e.Unit).HasMaxLength(32).IsRequired();
            builder.Property(e => e.Description).HasMaxLength(1000);
            builder.Property(e => e.CreatedAtUtc).IsRequired();
            builder.Property(e => e.UpdatedAtUtc).IsRequired();

            builder.HasOne<LogicalDevice>()
                .WithMany()
                .HasForeignKey(e => e.SourceDeviceId)
                .OnDelete(DeleteBehavior.Restrict);

            builder.HasOne(e => e.Location)
                .WithMany()
                .HasForeignKey(e => e.LocationId)
                .OnDelete(DeleteBehavior.SetNull);

            builder.HasOne(e => e.ParentMeter)
                .WithMany()
                .HasForeignKey(e => e.ParentMeterId)
                .OnDelete(DeleteBehavior.SetNull);

            builder.HasIndex(e => e.SourceDeviceId);
            builder.HasIndex(e => e.UtilityType);
            builder.HasIndex(e => e.LocationId);
        });

        modelBuilder.Entity<TariffPlan>(builder =>
        {
            builder.ToTable("tariff_plans", UtilitySchema);
            builder.HasKey(e => e.Id);
            builder.Property(e => e.Name).HasMaxLength(200).IsRequired();
            builder.Property(e => e.Currency).HasMaxLength(16).IsRequired();
            builder.Property(e => e.BillingPeriodStartDay).IsRequired();
            builder.Property(e => e.CreatedAtUtc).IsRequired();
            builder.Property(e => e.UpdatedAtUtc).IsRequired();

            builder.HasMany(e => e.Variables)
                .WithOne(e => e.TariffPlan)
                .HasForeignKey(e => e.TariffPlanId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasMany(e => e.Components)
                .WithOne(e => e.TariffPlan)
                .HasForeignKey(e => e.TariffPlanId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasOne(e => e.Formula)
                .WithOne(e => e.TariffPlan)
                .HasForeignKey<TariffFormula>(e => e.TariffPlanId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasIndex(e => e.UtilityType);
        });

        modelBuilder.Entity<TariffVariable>(builder =>
        {
            builder.ToTable("tariff_variables", UtilitySchema);
            builder.HasKey(e => e.Id);
            builder.Property(e => e.Name).HasMaxLength(100).IsRequired();
            builder.Property(e => e.Unit).HasMaxLength(32);
            builder.Property(e => e.MappingConfigJson).HasColumnType(JsonbColumnType);

            builder.HasMany(e => e.Rules)
                .WithOne(e => e.TariffVariable)
                .HasForeignKey(e => e.TariffVariableId)
                .OnDelete(DeleteBehavior.Cascade);

            builder.HasIndex(e => e.TariffPlanId);
        });

        modelBuilder.Entity<TariffFormula>(builder =>
        {
            builder.ToTable("tariff_formulas", UtilitySchema);
            builder.HasKey(e => e.Id);
            builder.Property(e => e.VariableCostExpression).HasMaxLength(2000).IsRequired();
            builder.Property(e => e.FixedCostExpression).HasMaxLength(2000).IsRequired();

            builder.HasIndex(e => e.TariffPlanId).IsUnique();
        });

        modelBuilder.Entity<TariffComponent>(builder =>
        {
            builder.ToTable("tariff_components", UtilitySchema);
            builder.HasKey(e => e.Id);
            builder.Property(e => e.Name).HasMaxLength(200).IsRequired();
            builder.Property(e => e.UsageVariableName).HasMaxLength(100);
            builder.Property(e => e.RateVariableName).HasMaxLength(100);
            builder.Property(e => e.Unit).HasMaxLength(32);

            builder.HasIndex(e => e.TariffPlanId);
        });

        modelBuilder.Entity<ScheduledCoefficientRule>(builder =>
        {
            builder.ToTable("scheduled_coefficient_rules", UtilitySchema);
            builder.HasKey(e => e.Id);
            builder.Property(e => e.DaysOfWeek).IsRequired();
            builder.Property(e => e.StartTime).IsRequired();
            builder.Property(e => e.EndTime).IsRequired();
            builder.Property(e => e.Value).IsRequired();

            builder.HasIndex(e => e.TariffVariableId);
            builder.HasIndex(e => new { e.TariffVariableId, e.Priority });
        });
    }

    private static void ConfigureLogicalDeviceAggregate(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LogicalDevice>(builder =>
        {
            builder.ToTable("logical_devices", "core", table => table.HasCheckConstraint("ck_logical_devices_retirement",
                "retired_at_utc IS NOT NULL OR (replaced_by_device_id IS NULL AND rehomed_source_id IS NULL)"));
            builder.HasKey(e => e.Id);
            builder.Property(e => e.DeviceType).HasMaxLength(50).IsRequired();
            builder.Property(e => e.FriendlyName).HasMaxLength(200).IsRequired();
            builder.Property(e => e.IsFriendlyNameUserSet).HasColumnName("friendly_name_user_set").HasDefaultValue(false);
            builder.Property(e => e.FailoverPolicy).HasConversion<int>();
            builder.Property(e => e.CreatedAtUtc).IsRequired();
            builder.Property(e => e.UpdatedAtUtc).IsRequired();
            builder.Property(e => e.LastActiveSourceId);
            builder.Property(e => e.RetiredAtUtc).HasColumnName("retired_at_utc");
            builder.Property(e => e.ReplacedByDeviceId).HasColumnName("replaced_by_device_id");
            builder.Property(e => e.RehomedSourceId).HasColumnName("rehomed_source_id");
            builder.HasIndex(e => e.RehomedSourceId).HasFilter("retired_at_utc IS NOT NULL");
            builder.HasIndex(e => e.ReplacedByDeviceId).HasFilter("replaced_by_device_id IS NOT NULL");
            builder.HasIndex(e => e.RetiredAtUtc).HasFilter("retired_at_utc IS NOT NULL");

            builder.Property(entity => entity.CriticalCapabilityKeysJson)
                .HasColumnName("critical_capability_keys_json")
                .HasColumnType(JsonbColumnType);

            builder.Property(entity => entity.BasicTilePreferences)
                .HasColumnName("basic_tile_preferences")
                .HasColumnType(JsonbColumnType)
                .HasConversion(
                    value => value == null ? null : System.Text.Json.JsonSerializer.Serialize(value),
                    value => value == null ? null : System.Text.Json.JsonSerializer.Deserialize<BasicTilePreferences>(value));

            builder.Property(entity => entity.FreshnessTtlSecondsOverride)
                .HasColumnName("freshness_ttl_seconds_override");

            builder.Property(entity => entity.ExcludeFromAverageTemperature)
                .HasDefaultValue(false)
                .HasColumnName("exclude_from_average_temperature");

            builder.HasOne(e => e.Room)
                .WithMany()
                .HasForeignKey(e => e.RoomId)
                .OnDelete(DeleteBehavior.SetNull);

            builder.HasMany(e => e.Sources)
                .WithOne()
                .HasForeignKey("LogicalDeviceId")
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeviceSource>(builder =>
        {
            builder.ToTable("device_sources", "core");
            builder.HasKey(e => e.Id);
            builder.Property(e => e.PluginInstanceId).IsRequired();
            builder.Property(e => e.ExternalId).HasMaxLength(200).IsRequired();
            builder.Property(e => e.DeviceType).HasMaxLength(50).IsRequired();
            builder.Property(e => e.FirmwareVersion).HasMaxLength(100);
            builder.Property(e => e.Health).HasConversion<int>();
            builder.Property(e => e.OfflineByHost).HasDefaultValue(false);
            builder.Property(e => e.LastSeenAtUtc).IsRequired();
            builder.Property(e => e.Priority).IsRequired();
            builder.Property(e => e.ReportedName).HasMaxLength(200);
            builder.Property(e => e.FriendlyName).HasMaxLength(200);
            builder.Ignore(e => e.DisplayName);
            builder.Ignore(e => e.ChannelLabels);
            builder.Property(e => e.ChannelLabelsJson).HasColumnType(JsonbColumnType);

            var capabilitiesConverter = new ValueConverter<IReadOnlyCollection<DeviceCapabilityDto>, string>(
                v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                v => JsonSerializer.Deserialize<List<DeviceCapabilityDto>>(v, (JsonSerializerOptions?)null) ?? new List<DeviceCapabilityDto>());

            var capabilitiesComparer = new ValueComparer<IReadOnlyCollection<DeviceCapabilityDto>>(
                (c1, c2) => (c1 == null && c2 == null) || (c1 != null && c2 != null && c1.SequenceEqual(c2)),
                c => c.Aggregate(0, (a, v) => HashCode.Combine(a, v.GetHashCode())),
                c => c.ToList());

            builder.Property(e => e.Capabilities)
                .HasField("capabilities")
                .HasConversion(capabilitiesConverter)
                .Metadata.SetValueComparer(capabilitiesComparer);

            builder.Property(e => e.Capabilities).HasColumnType(JsonbColumnType);

            builder.HasIndex("PluginInstanceId", "ExternalId").IsUnique();
        });

        modelBuilder.Entity<MergeSuggestion>(builder =>
        {
            builder.ToTable("merge_suggestions", "core");
            builder.HasKey(e => e.Id);
            builder.Property(e => e.LeftLogicalDeviceId).IsRequired();
            builder.Property(e => e.RightLogicalDeviceId).IsRequired();
            builder.Property(e => e.MatchKind).HasConversion<int>();
            builder.Property(e => e.MatchValue).HasMaxLength(200).IsRequired();
            builder.Property(e => e.Dismissed).IsRequired();
            builder.Property(e => e.CreatedAtUtc).IsRequired();
            builder.Property(e => e.DismissedAtUtc);

            builder.HasIndex(e => new { e.LeftLogicalDeviceId, e.RightLogicalDeviceId, e.MatchKind })
                .IsUnique()
                .HasDatabaseName("IX_merge_suggestions_pair_kind");
        });

    }

    private static void ConfigureBlueprintsSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<BlueprintRepository>(builder =>
        {
            builder.ToTable("blueprint_repositories", BlueprintsSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Url).HasMaxLength(500).IsRequired();
            builder.Property(entity => entity.Branch).HasMaxLength(IndexManifestLimits.BlueprintRepositoryBranch).IsRequired().HasDefaultValue("main");
            builder.Property(entity => entity.Path).HasMaxLength(500).IsRequired().HasDefaultValue("/");
            builder.Property(entity => entity.RawUrlTemplate).HasMaxLength(1000);
            builder.Property(entity => entity.Strategy).IsRequired().HasConversion<int>().HasDefaultValue(RepositoryStrategy.Branch)
                .HasSentinel(RepositoryStrategy.Branch);
            builder.Property(entity => entity.Ref).HasMaxLength(400);
            builder.Property(entity => entity.LastCommitSha).HasMaxLength(100);
            builder.Property(entity => entity.LastSyncStatus).IsRequired().HasConversion<int>();
            builder.Property(entity => entity.LastSyncError).HasMaxLength(2000);
            builder.Property(entity => entity.TrustLevel).IsRequired().HasConversion<int>();
            builder.Property(entity => entity.CreatedByUserId).IsRequired();
            builder.Property(entity => entity.CreatedUtc).IsRequired();
            builder.HasIndex(entity => entity.Enabled);
            builder.HasIndex(entity => entity.CredentialId);
            builder.Property(entity => entity.OwnerIndexId).IsRequired(false);
            builder.HasIndex(entity => entity.OwnerIndexId);
            builder.Property(entity => entity.OwnerIndexAdopted).IsRequired().HasDefaultValue(false);
        });

        modelBuilder.Entity<BlueprintCacheEntry>(builder =>
        {
            builder.ToTable("blueprint_cache_entries", BlueprintsSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.BlueprintId).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Version).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.Checksum).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.FetchedUtc).IsRequired();
            builder.HasOne(entity => entity.Repository)
                .WithMany()
                .HasForeignKey(entity => entity.RepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.RepositoryId, entity.BlueprintId }).IsUnique();
            builder.Ignore(entity => entity.ManifestKey);
            builder.Ignore(entity => entity.ContentKey);
        });

        modelBuilder.Entity<BlueprintInstallation>(builder =>
        {
            builder.ToTable("blueprint_installations", BlueprintsSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.BlueprintId).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.InstalledVersion).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.SourceVersion).HasMaxLength(100).IsRequired().HasDefaultValue("");
            builder.Property(entity => entity.PinnedToVersion).HasMaxLength(100);
            builder.Property(entity => entity.InstalledUtc).IsRequired();
            builder.Property(entity => entity.InstalledByUserId).IsRequired();
            builder.Property(entity => entity.InputBindingsJson)
                .HasColumnType(JsonbColumnType)
                .IsRequired()
                .HasDefaultValue("{}");
            builder.Property(entity => entity.Status)
                .IsRequired()
                .HasConversion<string>()
                .HasDefaultValue(Reeve.Domain.Entities.BlueprintInstallationStatus.Active);
            builder.Property(entity => entity.WorkflowSwitchedOffByBindingError)
                .IsRequired()
                .HasDefaultValue(false);
            builder.HasIndex(entity => entity.WorkflowId);
            builder.HasIndex(entity => new { entity.RepositoryId, entity.BlueprintId });
            builder.HasIndex(entity => entity.Status);
        });

        modelBuilder.Entity<BlueprintInstall>(builder =>
        {
            builder.ToTable("blueprint_installs", BlueprintsSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.BlueprintSlug).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Version).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.InstalledAtUtc).IsRequired();
            builder.Property(entity => entity.InstalledByUserId).IsRequired();
            builder.Property(entity => entity.IsDeleted).IsRequired().HasDefaultValue(false);
            builder.Property(entity => entity.DeletedAtUtc);
            builder.HasOne(entity => entity.Repository)
                .WithMany()
                .HasForeignKey(entity => entity.RepositoryId)
                .OnDelete(DeleteBehavior.Restrict);
            builder.HasIndex(entity => new { entity.RepositoryId, entity.BlueprintSlug, entity.InstalledAtUtc })
                .IsDescending(false, false, true);
            builder.HasIndex(entity => entity.IsDeleted);
            builder.Ignore(entity => entity.ObjectStorageKey);
        });

        modelBuilder.Entity<BlueprintRepositoryReleaseStaging>(builder =>
        {
            builder.ToTable("blueprint_repository_release_staging", BlueprintsSchema);
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.BlueprintId).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Version).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.Checksum).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.FetchedUtc).IsRequired();
            builder.HasOne(entity => entity.Repository)
                .WithMany()
                .HasForeignKey(entity => entity.RepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.RepositoryId, entity.BlueprintId });
            builder.Ignore(entity => entity.StagingManifestKey);
            builder.Ignore(entity => entity.StagingContentKey);
        });
    }

    private static void ConfigureWidgetsSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WidgetRepository>(builder =>
        {
            builder.ToTable("widget_repositories", "widgets");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.Name).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Url).HasMaxLength(500).IsRequired();
            builder.Property(entity => entity.Branch).HasMaxLength(200).IsRequired().HasDefaultValue("main");
            builder.Property(entity => entity.Path).HasMaxLength(500).IsRequired().HasDefaultValue("/");
            builder.Property(entity => entity.RawUrlTemplate).HasMaxLength(1000);
            builder.Property(entity => entity.Strategy).IsRequired().HasConversion<int>().HasDefaultValue(RepositoryStrategy.Branch)
                .HasSentinel(RepositoryStrategy.Branch);
            builder.Property(entity => entity.Ref).HasMaxLength(400);
            builder.Property(entity => entity.LastCommitSha).HasMaxLength(100);
            builder.Property(entity => entity.LastSyncStatus).IsRequired().HasConversion<int>();
            builder.Property(entity => entity.LastSyncError).HasMaxLength(2000);
            builder.Property(entity => entity.TrustLevel).IsRequired().HasConversion<int>();
            builder.Property(entity => entity.CreatedByUserId).IsRequired();
            builder.Property(entity => entity.CreatedUtc).IsRequired();
            builder.Property(entity => entity.OwnerIndexId).IsRequired(false);
            builder.HasIndex(entity => entity.OwnerIndexId);
            builder.Property(entity => entity.OwnerIndexAdopted).IsRequired().HasDefaultValue(false);
            builder.HasIndex(entity => entity.Enabled);
            builder.HasIndex(entity => entity.CredentialId);
        });

        modelBuilder.Entity<WidgetCacheEntry>(builder =>
        {
            builder.ToTable("widget_cache_entries", "widgets");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.WidgetId).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.Version).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.Checksum).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.IsTampered).IsRequired();
            builder.Property(entity => entity.FetchedUtc).IsRequired();
            builder.HasOne(entity => entity.Repository)
                .WithMany()
                .HasForeignKey(entity => entity.RepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.RepositoryId, entity.WidgetId }).IsUnique();
            builder.Ignore(entity => entity.ManifestKey);
            builder.Ignore(entity => entity.ContentKey);
            builder.Ignore(entity => entity.CacheFileKeyPrefix);
        });

        modelBuilder.Entity<WidgetInstallation>(builder =>
        {
            builder.ToTable("widget_installations", "widgets");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.WidgetId).HasMaxLength(200).IsRequired();
            builder.Property(entity => entity.InstalledVersion).HasMaxLength(100).IsRequired();
            builder.Property(entity => entity.PinnedToVersion).HasMaxLength(100);
            builder.Property(entity => entity.InstalledUtc).IsRequired();
            builder.Property(entity => entity.InstalledByUserId).IsRequired();
            builder.HasOne(entity => entity.Repository)
                .WithMany()
                .HasForeignKey(entity => entity.RepositoryId)
                .OnDelete(DeleteBehavior.Cascade);
            builder.HasIndex(entity => new { entity.RepositoryId, entity.WidgetId });
            builder.HasIndex(entity => entity.InstalledByUserId);
        });
    }

    private static void ConfigureWorkloadApplicationsSchema(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Reeve.Domain.Applications.WorkloadApplication>(builder =>
        {
            builder.ToTable("workload_applications", "core");
            builder.HasKey(entity => entity.Id);
            builder.Property(entity => entity.TypeId)
                .HasColumnName("type_id")
                .HasMaxLength(Reeve.Domain.Applications.WorkloadApplication.TypeIdMaxLength)
                .IsRequired();
            builder.Property(entity => entity.DisplayName)
                .HasColumnName("display_name")
                .HasMaxLength(Reeve.Domain.Applications.WorkloadApplication.DisplayNameMaxLength)
                .IsRequired();
            builder.Property(entity => entity.IsEnabled).HasColumnName("is_enabled").IsRequired();
            builder.Property(entity => entity.DeployedByUserId).HasColumnName("deployed_by_user_id");
            builder.Property(entity => entity.CreatedAtUtc).HasColumnName("created_at_utc").IsRequired();
            builder.Property(entity => entity.UpdatedAtUtc).HasColumnName("updated_at_utc").IsRequired();

            var converter = new ValueConverter<Reeve.Domain.Workloads.ConsentedDeploymentProfile, string>(
                model => Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.SerializeProfile(model),
                column => Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.DeserializeProfile(column)!);
            var comparer = new ValueComparer<Reeve.Domain.Workloads.ConsentedDeploymentProfile>(
                (a, b) => SerializeConsentedProfile(a) == SerializeConsentedProfile(b),
                v => SerializeConsentedProfile(v).GetHashCode(StringComparison.Ordinal),
                v => Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.DeserializeProfile(
                    Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.SerializeProfile(v))!);
            builder.Property(entity => entity.ConsentedProfile)
                .HasColumnName("consented_profile_json")
                .HasColumnType(JsonbColumnType)
                .HasConversion(converter)
                .IsRequired()
                .Metadata.SetValueComparer(comparer);

            builder.HasIndex(entity => entity.TypeId);
        });

        modelBuilder.Entity<Reeve.Domain.Applications.WorkloadApplicationRelease>(builder =>
        {
            builder.ToTable("workload_application_releases", "core");
            builder.HasKey(entity => new { entity.TypeId, entity.Version });
            builder.Property(entity => entity.TypeId)
                .HasColumnName("type_id")
                .HasMaxLength(Reeve.Domain.Applications.WorkloadApplication.TypeIdMaxLength);
            builder.Property(entity => entity.Version).HasColumnName("version").HasColumnType("text");
            builder.Property(entity => entity.DeploymentJson)
                .HasColumnName("deployment_json")
                .HasColumnType("text")
                .IsRequired();
            builder.Property(entity => entity.RecordedAtUtc).HasColumnName("recorded_at_utc").IsRequired();
        });
    }

    private static string SerializeConsentedProfile(Reeve.Domain.Workloads.ConsentedDeploymentProfile? profile)
        => Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.SerializeProfileOrEmpty(profile);
}
