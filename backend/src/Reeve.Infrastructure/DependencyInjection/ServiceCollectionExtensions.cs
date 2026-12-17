using Reeve.Egress;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Workloads.ManagedState;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Application.Cameras.MediaPlane;
using System.Diagnostics.Metrics;
using System.Net.Security;
using System.Security.Claims;
using System.Text;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Administration;
using Reeve.Application.Analytics;
using Reeve.Application.Auditing;
using Reeve.Application.Authentication;
using Reeve.Application.Secrets;
using Reeve.Application.Authorization;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Workloads.DependencyInjection;
using ReeveWorkflow.Editor;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;
using ReeveWorkflow.Redis;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Administration;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.Dashboard;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Workflows.Reconciling;
using Reeve.Infrastructure.Scenes;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Application.Blueprints;
using Reeve.Application.Bootstrap;
using Reeve.Application.Dashboard;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Geofences;
using Reeve.Application.Helpers;
using Reeve.Application.Household;
using Reeve.Application.Integrations;
using Reeve.Application.Locations;
using Reeve.Application.Plugins;
using Reeve.Application.Repairs;
using Reeve.Application.Security;
using Reeve.Application.UserPreferences;
using Reeve.Application.Users;
using Reeve.Application.Utility;
using Reeve.Application.Widgets;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Bootstrap;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Discovery.Mdns;
using Reeve.Infrastructure.Geofences;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.RateLimiting;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.UserPreferences;
using Reeve.Infrastructure.Users;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Widgets;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.ObjectStorage;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Debug;
using StackExchange.Redis;
using IDeviceService = Reeve.Application.Devices.IDeviceService;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.DependencyInjection;

public static class ServiceCollectionExtensions
{
    internal static IServiceCollection AddWorkflowBlockRegistry(this IServiceCollection services) =>
        services.AddSingleton<WorkflowBlockRegistry>(sp => new WorkflowBlockRegistry(
            sp.GetServices<IWorkflowBlockFactory>(),
            sp.GetServices<IWorkflowBlockRegistration>(),
            sp.GetRequiredService<Reeve.Application.Configuration.IDeploymentCapabilities>().IsOn(Reeve.Application.Configuration.CapabilitySwitches.CSharpScripting),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorkflowBlockRegistry>()));

    private const string CommandTimeoutConfigKey = "Database:CommandTimeoutSeconds";

    public static IServiceCollection AddCoordinationOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(configuration);
        services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<Reeve.Infrastructure.Cluster.CoordinationOptions>,
            Reeve.Infrastructure.Cluster.CoordinationOptionsValidator>();
        services.AddOptions<Reeve.Infrastructure.Cluster.CoordinationOptions>()
            .Bind(configuration.GetSection(Reeve.Infrastructure.Cluster.CoordinationOptions.SectionName))
            .ValidateOnStart();
        return services;
    }

    internal static IServiceCollection AddWorkflowBlockFacadeScope(this IServiceCollection services) =>
        services.AddScoped<Automations.Seams.WorkflowBlockFacadeScope>();

    internal static readonly ReeveWorkflow.Core.Model.WorkflowSuspensionKind[] WakerKinds =
    [
        ReeveWorkflow.Core.Model.WorkflowSuspensionKind.WaitForTrigger,
        ReeveWorkflow.Core.Model.WorkflowSuspensionKind.WaitTemplate,
        ReeveWorkflow.Core.Model.WorkflowSuspensionKind.Sleep,
        ReeveWorkflow.Core.Model.WorkflowSuspensionKind.SubWorkflow,
        ReeveWorkflow.Core.Model.WorkflowSuspensionKind.Predicate
    ];

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration, IWebHostEnvironment environment, bool migrateOnly = false)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDeploymentCapabilities(configuration);
        services.AddSingleton<Reeve.Application.Versioning.IHostRuntimeVersion>(sp => new Reeve.Application.Versioning.HostRuntimeVersion(
            Environment.Version.Major,
            sp.GetRequiredService<Reeve.Application.Versioning.IAppVersionProvider>().Version,
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Reeve.Infrastructure.Versioning.CompatibilityOptions>>().Value.CompatibilityEnforcement
                == Reeve.Application.Versioning.CompatibilityEnforcementMode.Warn));
        services.AddOptions<Reeve.Infrastructure.Alerts.AlertRetentionOptions>()
            .Bind(configuration.GetSection(Reeve.Infrastructure.Alerts.AlertRetentionOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<Reeve.Infrastructure.Alerts.AlertRetentionOptions>, Reeve.Infrastructure.Alerts.AlertRetentionOptionsValidator>();
        Reeve.Infrastructure.Alerts.AlertStoreRegistration.AddAlertStore(services);
        services.AddHostedService<Reeve.Infrastructure.Alerts.AlertRaiseFlushHostedService>();
        services.AddReeveJob<Reeve.Infrastructure.Alerts.AlertMaintenanceJob>(Reeve.Infrastructure.Alerts.AlertMaintenanceJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddScoped<Reeve.Infrastructure.Alerts.Delivery.IAlertDeliveryOutbox, Reeve.Infrastructure.Alerts.Delivery.EfAlertDeliveryOutbox>();
        services.AddScoped<Reeve.Infrastructure.Alerts.Delivery.IAlertDeliveryRecheck, Reeve.Infrastructure.Alerts.Delivery.EfAlertDeliveryRecheck>();
        services.AddSingleton<Reeve.Infrastructure.Alerts.Delivery.IAlertNotificationSinkResolver, Reeve.Infrastructure.Alerts.Delivery.PluginAlertNotificationSinkResolver>();
        services.AddScoped<Reeve.Infrastructure.Alerts.Delivery.AlertDeliveryDispatcher>();
        services.AddReeveJob<Reeve.Infrastructure.Alerts.AlertDeliveryJob>(Reeve.Infrastructure.Alerts.AlertDeliveryJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddSingleton<Reeve.Application.Alerts.IOpenAlertReader, Reeve.Infrastructure.Alerts.EfOpenAlertReader>();
        services.AddScoped<Reeve.Application.Alerts.ClusterWorkloadAlertReconciler>();
        services.AddScoped<Reeve.Application.Alerts.FailedWorkloadAlerts>();
        services.AddReeveJob<Reeve.Infrastructure.Cluster.ClusterWorkloadAlertJob>(Reeve.Infrastructure.Cluster.ClusterWorkloadAlertJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddSingleton<Reeve.Application.ReplicaStatus.IPluginInstanceNames, Reeve.Infrastructure.Plugins.EfPluginInstanceNames>();
        services.AddSingleton<Reeve.Application.ReplicaStatus.IReplicaRosterReader, Reeve.Infrastructure.Cluster.ReplicaStatus.ReplicaRosterReader>();
        services.AddSingleton(sp =>
        {
            var handles = sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledHandles>();
            return new Reeve.Infrastructure.Plugins.Pools.LocalHostedPools(
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolPresence>(),
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolPlacements>(),
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.IPluginInstanceManager>(),
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.IPluginAssemblyChangeStore>(),
                poolReplica => handles.Holds<Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds.PooledFeedSubscription>(
                    new Reeve.Infrastructure.Plugins.Pools.PoolReplicaId(poolReplica)));
        });
        services.AddSingleton<Reeve.Application.ReplicaStatus.IPoolAlertFacts>(sp => new Reeve.Infrastructure.Plugins.Pools.PoolAlertFactsReader(
            sp.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginRegistry>,
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolAssignments>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.LocalHostedPools>,
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.HostStartMoment>()));
        services.AddSingleton<Reeve.Application.ReplicaStatus.IPoolHostTable, Reeve.Infrastructure.Cluster.ReplicaStatus.ReplicaPoolHostTable>();
        services.AddSingleton<Reeve.Application.ReplicaStatus.ReplicaLivenessStamper>();
        services.AddSingleton<Reeve.Application.ReplicaStatus.ReplicaBootStatePruner>();
        services.TryAddSingleton<HeldUnitKinds>();
        services.AddManagedConfigurationReporting();
        services.AddAppliedSnapshotKernel();
        services.AddReeveJob<Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotExecutor>(
            Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotExecutor.Key, Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotExecutor.Eligibility);
        services.AddReeveJob<Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotRetentionJob>(
            Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotRetentionJob.Key, Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotRetentionJob.Eligibility);
        services.AddScoped<Reeve.Application.Configuration.Snapshots.IAppliedSnapshotStatusReader, Reeve.Infrastructure.Configuration.Snapshots.EfAppliedSnapshotStatusReader>();
        services.AddWorkloadManagedState();
        services.AddClusterStatusSection<Reeve.Infrastructure.Cluster.ReplicaStatus.ReeveStatusSection>();
        services.AddSingleton<Reeve.Application.ReplicaStatus.ReplicaStatusAlertReconciler>();
        services.AddReeveJob<Reeve.Infrastructure.Cluster.ReplicaStatus.ReplicaStatusAlertJob>(Reeve.Infrastructure.Cluster.ReplicaStatus.ReplicaStatusAlertJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddSingleton<Reeve.Infrastructure.Security.ITlsRejectionSink, Reeve.Infrastructure.Security.AlertTlsRejectionSink>();
        services.TryAddSingleton<Reeve.Infrastructure.Security.OpenTlsRejections>();
        services.AddHostedService<Reeve.Infrastructure.Security.TlsRejectionClearService>();
        services.TryAddSingleton<Reeve.Infrastructure.Security.OpenEgressAlerts>();
        services.AddHostedService<Reeve.Infrastructure.Security.EgressAlertClearService>();
        services.AddScoped<Reeve.Infrastructure.Alerts.AlertQueryService>();
        services.AddScoped<Reeve.Application.Alerts.IAlertQuery>(sp => sp.GetRequiredService<Reeve.Infrastructure.Alerts.AlertQueryService>());
        services.AddScoped<Reeve.Application.Alerts.IAlertAudience>(sp => sp.GetRequiredService<Reeve.Infrastructure.Alerts.AlertQueryService>());
        services.AddScoped<Reeve.Application.Alerts.IAlertSignInStateStore, Reeve.Infrastructure.Alerts.EfAlertSignInStateStore>();
        services.AddScoped<Reeve.Application.Alerts.AlertActionService>();
        RegisterSecretProviders(services, configuration);
        services.AddOptions<KnownSecretRegistryOptions>()
            .Bind(configuration.GetSection("Observability:KnownSecrets"))
            .Validate(options => options.MinimumLength > 0 && options.MaximumValues > 0
                && options.MaximumMemoryBytes > 0 && options.MaximumObservedValueBytes > 0
                && options.RotationRetention >= TimeSpan.Zero);
        services.TryAddSingleton<KnownSecretRegistry>(sp => new KnownSecretRegistry(
            sp.GetRequiredService<IOptions<KnownSecretRegistryOptions>>().Value));
        services.TryAddSingleton<IKnownSecretRegistry>(sp => sp.GetRequiredService<KnownSecretRegistry>());
        services.TryAddSingleton<IHubCredentialRevocationNotifier, Reeve.Infrastructure.Authentication.ClusterHubCredentialRevocationNotifier>();
        services.AddDataProtection()
            .PersistKeysToDbContext<ReeveDbContext>();
        services.AddDataProtectionKekEncryptor();
        services.AddMemoryCache();

        services.AddAuthorizationCaches(configuration);

        services
            .AddOptions<RedisOptions>()
            .Bind(configuration.GetSection(RedisOptions.SectionName))
            .ValidateAnnotations<RedisOptions, RedisOptionsAnnotationsValidator>(RedisOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<RedisOptions>, RedisOptionsValidator>();
        services.AddSingleton<IValidateOptions<RedisOptions>, RedisStartupWaitValidator>();

        services.AddSingleton<IConnectionMultiplexer>(sp =>
            ReeveRedisConfiguration.Connect(sp.GetRequiredService<IOptions<RedisOptions>>().Value.ConnectionString));
        services.AddScoped<RedisSessionStore>();
        services.AddScoped<ISessionStore>(sp => new Reeve.Infrastructure.Authentication.AlertSignInSessionStore(
            sp.GetRequiredService<RedisSessionStore>(),
            sp.GetRequiredService<Reeve.Application.Alerts.IAlertSignInStateStore>(),
            sp.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Reeve.Infrastructure.Authentication.AlertSignInSessionStore>>()));
        services.AddSingleton<SessionSlideThrottle>();
        services.AddScoped<IUserGrantSource, DatabaseUserGrantSource>();
        services.AddSingleton<OidcRoleSyncGate>();
        services.AddScoped<Reeve.Application.Configuration.IOidcSettingsReader, OidcSettingsReader>();
        services.AddSingleton(sp => new OidcSettingsResolver(
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<IntegrationSettingsStore>>(),
            sp.GetRequiredService<Reeve.Application.Abstractions.IKnownSecretRegistry>()));
        services.AddSingleton<RedisHealthCheck>();
        services.AddSingleton<Reeve.Infrastructure.HealthChecks.CoordinationPeerMonitor>();
        services.AddSingleton<Reeve.Infrastructure.HealthChecks.ICoordinationPeerStatus>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.HealthChecks.CoordinationPeerMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<Reeve.Infrastructure.HealthChecks.CoordinationPeerMonitor>());
        services.AddSingleton<Reeve.Infrastructure.HealthChecks.CoordinationHealthCheck>();

        services
            .AddOptions<RateLimitingStorageOptions>()
            .Bind(configuration.GetSection(RateLimitingStorageOptions.SectionName))
            .ValidateAnnotations<RateLimitingStorageOptions, RateLimitingStorageOptionsAnnotationsValidator>(RateLimitingStorageOptions.SectionName)
            .ValidateOnStart();
        services.AddDistributedRateLimitStorage();

        var ownershipCoordinationMode = new OwnershipCoordinationMode(
            Options.Create(configuration.GetSection(Reeve.Infrastructure.Cluster.CoordinationOptions.SectionName).Get<Reeve.Infrastructure.Cluster.CoordinationOptions>()
                ?? new Reeve.Infrastructure.Cluster.CoordinationOptions()));
        services.AddSingleton<IOwnershipCoordinationMode>(ownershipCoordinationMode);
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode,
            Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReplicationMode>();

        services.AddSingleton<Reeve.Infrastructure.Cluster.MatterBridgeInboundFrameRelay>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeInboundFrameRelay>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.MatterBridgeInboundFrameRelay>());
        if (ownershipCoordinationMode.IsClustered)
        {
            services.AddSingleton<Reeve.Infrastructure.Cluster.MatterBridgeLiveStateRelay>();
            services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeLiveStateRelay>(sp =>
                sp.GetRequiredService<Reeve.Infrastructure.Cluster.MatterBridgeLiveStateRelay>());
            services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeButtonPressRelay,
                Reeve.Infrastructure.Cluster.MatterBridgeButtonPressRelay>();
            services.AddHostedService<Reeve.Infrastructure.Cluster.MatterBridgeLiveStateForwarder>();
            services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.Feeds.PooledFeedStatePublisher>();
            services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IRemoteRefreshObserver>(sp =>
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.Feeds.PooledFeedStatePublisher>());
            services.AddHostedService(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.Feeds.PooledFeedStatePublisher>());
        }
        else
        {
            services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeLiveStateRelay,
                Reeve.Infrastructure.Integrations.MatterBridge.LocalMatterBridgeLiveStateRelay>();
            services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeButtonPressRelay,
                Reeve.Infrastructure.Integrations.MatterBridge.LocalMatterBridgeButtonPressRelay>();
        }

        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeLinkClient>(sp =>
            ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeLinkClient>(
                sp, new Lazy<Reeve.Cluster.IClusterAsk>(() => sp.GetRequiredService<Reeve.Cluster.IClusterAsk>())));

        services.AddSingleton<Reeve.Infrastructure.Cluster.ReplicaProcessIdentity>();
        services.AddSingleton<Reeve.Infrastructure.Cluster.Ask.ReplicaRelayEnvelope>();
        services.AddSingleton<Reeve.Infrastructure.Cluster.Ask.ReeveMemberAskDispatcher>();
        services.AddClusterMemberAskHandler<Reeve.Infrastructure.Cluster.Ask.ReeveMemberAskDispatcher>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Cluster.ClusterAskReplicaRequestRelay>(
            sp, new Lazy<Reeve.Cluster.IClusterAsk>(() => sp.GetRequiredService<Reeve.Cluster.IClusterAsk>()), TimeProvider.System));
        services.AddSingleton<IReplicaRequestRelay>(sp => sp.GetRequiredService<Reeve.Infrastructure.Cluster.ClusterAskReplicaRequestRelay>());
        services.AddSingleton<IOwnerRouter>(sp => ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Cluster.ClusterOwnerRouter>(
            sp, new Lazy<Reeve.Cluster.IClusterAsk>(() => sp.GetRequiredService<Reeve.Cluster.IClusterAsk>())));

        services.AddSingleton<Reeve.Infrastructure.Cluster.ReplicaEligibility>();

        services.AddSingleton<Reeve.Infrastructure.Cluster.IReplicaIdConflictReporter, Reeve.Infrastructure.Cluster.ReplicaIdConflictReporter>();
        services.AddSingleton<Reeve.Infrastructure.Cluster.ReplicaIdConflictAlertReconciler>();
        services.AddReeveJob<Reeve.Infrastructure.Cluster.ReplicaIdConflictAlertJob>(Reeve.Infrastructure.Cluster.ReplicaIdConflictAlertJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddSingleton<IHostBuildConsensus, Reeve.Infrastructure.Cluster.HostBuildConsensus>();
        services.AddCoordinationOptions(configuration);

        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Cluster.ReplicaIdConflictCheckHostedService>(
            sp, TimeProvider.System));

        services
            .AddOptions<TriggerRunOptions>()
            .Bind(configuration.GetSection(TriggerRunOptions.SectionName))
            .ValidateAnnotations<TriggerRunOptions, TriggerRunOptionsAnnotationsValidator>(TriggerRunOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<Reeve.Infrastructure.Automations.TriggerRunDispatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<Reeve.Infrastructure.Automations.TriggerRunDispatcher>());

        services.AddHostedService<Reeve.Infrastructure.Workloads.Consent.WorkloadHostBootStep>();

        services
            .AddOptions<PostgresOptions>()
            .Bind(configuration.GetSection(PostgresOptions.SectionName))
            .ValidateAnnotations<PostgresOptions, PostgresOptionsAnnotationsValidator>(PostgresOptions.SectionName)
            .ValidateOnStart();

        services
            .AddOptions<JwtOptions>()
            .Bind(configuration.GetSection(JwtOptions.SectionName))
            .ValidateAnnotations<JwtOptions, JwtOptionsAnnotationsValidator>(JwtOptions.SectionName)
            .ValidateOnStart();

        services.AddOidcOptions(configuration);

        services
            .AddOptions<BootstrapAdminOptions>()
            .Bind(configuration.GetSection(BootstrapAdminOptions.SectionName))
            .ValidateAnnotations<BootstrapAdminOptions, BootstrapAdminOptionsAnnotationsValidator>(BootstrapAdminOptions.SectionName)
            .ValidateOnStart();

        services
            .AddOptions<DemoModeOptions>()
            .Bind(configuration.GetSection(DemoModeOptions.SectionName));

        services
            .AddOptions<AuditOptions>()
            .Bind(configuration.GetSection(AuditOptions.SectionName))
            .ValidateAnnotations<AuditOptions, AuditOptionsAnnotationsValidator>(AuditOptions.SectionName)
            .ValidateOnStart();

        services
            .AddOptions<EgressLogOptions>()
            .Bind(configuration.GetSection(EgressLogOptions.SectionName))
            .ValidateAnnotations<EgressLogOptions, EgressLogOptionsAnnotationsValidator>(EgressLogOptions.SectionName)
            .Validate(
                o => o.FlushWindow > TimeSpan.Zero && o.FlushWindow <= TimeSpan.FromMinutes(5),
                "EgressLog:FlushWindow must be greater than zero and at most 5 minutes.")
            .ValidateOnStart();

        services
            .AddOptions<AnalyticsOptions>()
            .Bind(configuration.GetSection(AnalyticsOptions.SectionName))
            .ValidateAnnotations<AnalyticsOptions, AnalyticsOptionsAnnotationsValidator>(AnalyticsOptions.SectionName)
            .ValidateOnStart();

        services
            .AddOptions<TelemetryIngestOptions>()
            .Bind(configuration.GetSection(TelemetryIngestOptions.SectionName))
            .Validate(
                o => o.SourceTimeWindow > TimeSpan.Zero && o.SourceTimeWindow <= TimeSpan.FromDays(1),
                "TelemetryIngest:SourceTimeWindow must be greater than zero and at most one day.")
            .Validate(
                o => o.CopyDedupWindow > TimeSpan.Zero && o.CopyDedupWindow <= TimeSpan.FromMinutes(1),
                "TelemetryIngest:CopyDedupWindow must be greater than zero and at most one minute.")
            .Validate(
                o => o.CopyClaimCommitWindow >= o.CopyDedupWindow && o.CopyClaimCommitWindow <= TimeSpan.FromHours(1),
                "TelemetryIngest:CopyClaimCommitWindow must be at least CopyDedupWindow and at most one hour.")
            .ValidateOnStart();

        services
            .AddOptions<DeviceIngestOptions>()
            .Bind(configuration.GetSection(DeviceIngestOptions.SectionName))
            .Validate(
                o => o.BatchWindow >= TimeSpan.Zero && o.BatchWindow <= TimeSpan.FromMilliseconds(500),
                "DeviceIngest:BatchWindow must be between zero and 500 milliseconds.")
            .Validate(
                o => o.QueueBudgetsAreValid(),
                "DeviceIngest queue byte budgets and item overhead must be positive, with process and realtime budgets at least the sink budget and item overhead plus a minimal item within the sink budget.")
            .ValidateOnStart();

        services.AddSingleton<Reeve.Infrastructure.Plugins.DeviceIngestQueueBudget>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.RealtimePushQueueBudget>();

        services
            .AddOptions<LoginLockoutOptions>()
            .Bind(configuration.GetSection(LoginLockoutOptions.SectionName))
            .ValidateAnnotations<LoginLockoutOptions, LoginLockoutOptionsAnnotationsValidator>(LoginLockoutOptions.SectionName)
            .ValidateOnStart();

        services
            .AddOptions<DatabaseStartupOptions>()
            .Bind(configuration.GetSection(DatabaseStartupOptions.SectionName));

        services
            .AddOptions<Reeve.Infrastructure.Onboarding.OnboardingSessionOptions>()
            .Bind(configuration.GetSection(Reeve.Infrastructure.Onboarding.OnboardingSessionOptions.SectionName));
        services
            .AddOptions<Reeve.Infrastructure.Onboarding.DeviceOnboardingServiceOptions>()
            .Bind(configuration.GetSection(Reeve.Infrastructure.Onboarding.DeviceOnboardingServiceOptions.SectionName));

        services
            .AddOptions<BootstrapOptions>()
            .Bind(configuration.GetSection(BootstrapOptions.SectionName))
            .ValidateAnnotations<BootstrapOptions, BootstrapOptionsAnnotationsValidator>(BootstrapOptions.SectionName);
        services.AddSingleton<IBootStateStore, DbBootStateStore>();

        services.AddSingleton<IReplicaBootStateStore, ReplicaBootStateStore>();

        services.AddSingleton<Reeve.Infrastructure.Cluster.IRecoveryHostTerminator>(sp =>
            new Reeve.Infrastructure.Cluster.HostLifetimeRecoveryTerminator(
                sp.GetRequiredService<IHostApplicationLifetime>(), TimeProvider.System,
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cluster.HostLifetimeRecoveryTerminator>>()));
        services.AddSingleton<IRunningReplicas>(sp => new Reeve.Infrastructure.Cluster.ClusterRunningReplicas(
            sp.GetRequiredService<Reeve.Cluster.IClusterStatus>(), TimeProvider.System));
        services.AddSingleton<Reeve.Infrastructure.Cluster.RecoveryRestartCoordinator>();
        services.AddHostedService<Reeve.Infrastructure.Cluster.RecoveryRestartRelayHandler>();

        var boundConnectionString = RegisterDatabaseAndAuthentication(services, configuration, migrateOnly);
        RegisterAuthorizationAndOptions(services, configuration);
        RegisterWorkloadHost(services, configuration, boundConnectionString, ownershipCoordinationMode);
        RegisterApplicationServices(services, configuration);

        RegisterAutomationPlugins(services);
        RegisterDiscovery(services, configuration);
        RegisterHelpers(services, configuration);

        return services;
    }

    private static string RegisterDatabaseAndAuthentication(IServiceCollection services, IConfiguration configuration, bool migrateOnly)
    {
        var bootstrapAdminOptions = configuration.GetSection(BootstrapAdminOptions.SectionName).Get<BootstrapAdminOptions>();
        if (string.IsNullOrWhiteSpace(bootstrapAdminOptions?.InitialPassword))
        {
            throw new InvalidOperationException("BootstrapAdmin:InitialPassword must be configured.");
        }

        var connectionString = configuration.GetConnectionString("PrimaryDatabase")
            ?? throw new InvalidOperationException("Connection string 'PrimaryDatabase' is not configured.");
        var jwtOptions = configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();

        if (!migrateOnly && string.IsNullOrWhiteSpace(configuration[$"{JwtOptions.SectionName}:SigningKey"]))
        {
            throw new InvalidOperationException("Authentication:Jwt:SigningKey must be configured.");
        }

        var oidcOptions = configuration.GetSection(OidcOptions.SectionName).Get<OidcOptions>() ?? new OidcOptions();

        if (!migrateOnly && string.IsNullOrWhiteSpace(oidcOptions.StateSigningKey))
        {
            throw new InvalidOperationException("Authentication:Oidc:StateSigningKey must be configured.");
        }

        var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SigningKey));

        var npgsqlBuilder = Persistence.PrimaryConnectionString.Bound(configuration, connectionString);
        var poolMaxSize = npgsqlBuilder.MaxPoolSize;
        var poolConnectionTimeoutSeconds = npgsqlBuilder.Timeout;
        var boundConnectionString = npgsqlBuilder.ConnectionString;

        void ConfigurePrimaryContext(IServiceProvider serviceProvider, DbContextOptionsBuilder options, string connection)
        {
            options.UseNpgsql(connection, npgsqlOptions =>
            {
                npgsqlOptions.CommandTimeout(configuration.GetValue<int?>(CommandTimeoutConfigKey) ?? 30);
                npgsqlOptions.MigrationsAssembly(typeof(ReeveDbContext).Assembly.FullName);
            }).UseTimescaleDb()
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, Persistence.ReeveModelCacheKeyFactory>()
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));

            var interceptors = serviceProvider.GetServices<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>().ToArray();
            if (interceptors.Length > 0)
            {
                options.AddInterceptors(interceptors);
            }

            options.UseReeveClusterCapture(serviceProvider);
        }

        services.AddDbContextPool<ReeveDbContext>((serviceProvider, options) =>
            ConfigurePrimaryContext(serviceProvider, options, boundConnectionString));

        var objectStoragePool = new NpgsqlConnectionStringBuilder(boundConnectionString)
        {
            MaxPoolSize = configuration.GetValue<int?>("Database:ObjectStoragePool:MaxSize") ?? 8,
            ApplicationName = (string.IsNullOrEmpty(npgsqlBuilder.ApplicationName) ? "reeve" : npgsqlBuilder.ApplicationName)
                + "-object-storage",
        };
        services.AddPooledDbContextFactory<ObjectStorageGateDbContext>((serviceProvider, options) =>
            ConfigurePrimaryContext(serviceProvider, options, objectStoragePool.ConnectionString));

        RegisterWorkflowEngine(services, configuration, boundConnectionString);

        var replicaConnectionString = configuration.GetConnectionString("ReplicaDatabase");
        string readConnectionString;
        if (string.IsNullOrWhiteSpace(replicaConnectionString))
        {
            readConnectionString = boundConnectionString;
        }
        else
        {
            var replicaPoolMaxSize = configuration.GetValue<int?>("Database:ReplicaPool:MaxSize") ?? poolMaxSize;
            readConnectionString = new NpgsqlConnectionStringBuilder(replicaConnectionString)
            {
                MaxPoolSize = replicaPoolMaxSize,
                ConnectionIdleLifetime = 300,
                Timeout = poolConnectionTimeoutSeconds,
            }.ConnectionString;
        }

        services.AddDbContextPool<ReeveReadDbContext>((serviceProvider, options) =>
        {
            options.UseNpgsql(readConnectionString, npgsqlOptions =>
            {
                npgsqlOptions.CommandTimeout(configuration.GetValue<int?>(CommandTimeoutConfigKey) ?? 30);
            }).UseTimescaleDb()
            .ReplaceService<Microsoft.EntityFrameworkCore.Infrastructure.IModelCacheKeyFactory, Persistence.ReeveModelCacheKeyFactory>()
            .UseQueryTrackingBehavior(Microsoft.EntityFrameworkCore.QueryTrackingBehavior.NoTracking)
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.PendingModelChangesWarning));

            var readInterceptors = serviceProvider.GetServices<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>().ToArray();
            if (readInterceptors.Length > 0)
            {
                options.AddInterceptors(readInterceptors);
            }
            options.UseReeveClusterCapture(serviceProvider);
        });

        services.AddSingleton<Reeve.Infrastructure.Cluster.Generations.ReconcileDbContextFactory>();

        services
            .AddAuthentication(options =>
            {
                options.DefaultScheme = SessionCookieDefaults.SchemeName;
                options.DefaultAuthenticateScheme = SessionCookieDefaults.SchemeName;
                options.DefaultChallengeScheme = SessionCookieDefaults.SchemeName;
            })
            .AddScheme<SessionCookieAuthenticationOptions, SessionCookieAuthenticationHandler>(
                SessionCookieDefaults.SchemeName, options => options.TimeProvider = TimeProvider.System)
            .AddScheme<PatAuthenticationOptions, PatAuthenticationHandler>(PatAuthenticationDefaults.SchemeName, _ => { })
            .AddScheme<WorkloadRestAuthenticationOptions, WorkloadRestAuthenticationHandler>(WorkloadRestAuthenticationDefaults.SchemeName, _ => { })
            .AddPolicyScheme(PatAuthenticationDefaults.CookieOrPatSchemeName, PatAuthenticationDefaults.CookieOrPatSchemeName, options =>
            {
                options.ForwardDefaultSelector = SelectCookieOrPatScheme;
            })
            .AddPolicyScheme(
                WorkloadRestAuthenticationDefaults.CookieOrPatOrWorkloadRestSchemeName,
                WorkloadRestAuthenticationDefaults.CookieOrPatOrWorkloadRestSchemeName,
                options =>
                {
                    options.ForwardDefaultSelector = context =>
                        WorkloadRestAuthenticationDefaults.SelectScheme(context.Request.Headers.Authorization.ToString());
                })
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwtOptions.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwtOptions.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = signingKey,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                    NameClaimType = ClaimTypes.Name,
                    RoleClaimType = AuthenticationConstants.RolesClaim
                };
            });

        return boundConnectionString;
    }

    private static void RegisterAuthorizationAndOptions(IServiceCollection services, IConfiguration configuration)
    {
        services.AddAuthorization(ReeveAuthorizationPolicies.Add);

        services
            .AddOptions<WorkflowOptions>()
            .Bind(configuration.GetSection(WorkflowOptions.SectionName))
            .ValidateAnnotations<WorkflowOptions, WorkflowOptionsAnnotationsValidator>(WorkflowOptions.SectionName)
            .Validate(options => options.MaxPayloadValueBytes > 0, "MaxPayloadValueBytes must be greater than 0")
            .ValidateOnStart();

        services
            .AddOptions<AutomationFreshnessOptions>()
            .Bind(configuration.GetSection(AutomationFreshnessOptions.SectionName));

        services.AddNativePluginBoot(configuration);
        services.AddSingleton<Reeve.Infrastructure.Plugins.Runtime.PluginRuntimeRecords>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Runtime.ITargetableTypes,
            Reeve.Infrastructure.Plugins.Runtime.EfTargetableTypes>();
        services.AddSingleton<Reeve.Application.Workflows.ILiveRunsUsingBlocks, Reeve.Infrastructure.Workflows.LiveRunsUsingBlocks>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.NativeBlockRetirements(
            sp.GetRequiredService<WorkflowBlockRegistry>(),
            sp.GetRequiredService<NativeBootLedger>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Runtime.PluginRuntimeRecords>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginTypeActivationGate>(),
            sp.GetRequiredService<Reeve.Application.Workflows.ILiveRunsUsingBlocks>(),
            TimeProvider.System,
            sp.GetRequiredService<IHostApplicationLifetime>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.NativeBlockRetirements>>(),
            sp.GetRequiredService<IOptions<Reeve.Cluster.ClusterOptions>>().Value.ActionTimeBudget));
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(
            sp.GetRequiredService<ReeveWorkflow.Core.Compilation.IWorkflowTypeRegistry>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber>>()));
        services.AddSingleton(sp =>
        {
            var registrar = new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar(
                sp.GetRequiredService<IPluginAssemblyPaths>(),
                sp.GetRequiredService<ReeveWorkflow.Core.Compilation.IWorkflowTypeRegistry>(),
                sp.GetRequiredService<WorkflowBlockRegistry>(),
                sp.GetRequiredService<TriggerPluginRegistry>(),
                sp.GetRequiredService<AutomationTriggerReloader>(),
                sp.GetRequiredService<NativeBootLedger>(),
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.Runtime.PluginRuntimeRecords>(),
                sp.GetRequiredService<Reeve.Application.Bootstrap.ISafeModeState>(),
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTriggerServices>(),
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolAssignments>(),
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberSlots>(),
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginTypeActivationGate>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar>>(),
                sp.GetRequiredService<NativePluginBoot>().PartsOwners);
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeVerification>().Refused += registrar.Withdraw;
            return registrar;
        });
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPartsBoot>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPartsPlacement>(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsPlacement(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeVerification>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Egress.PoolEgressAccess>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeRelease, Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeRelease>();
        services.AddSingleton<NativeRegistrar>();
        services.AddSingleton<INativePluginTypeRegistrar>(sp => sp.GetRequiredService<NativeRegistrar>());
        services.AddSingleton<InfrastructureDeviceStateFeed>();
        services.AddSingleton<IDeviceStateFeed>(sp => sp.GetRequiredService<InfrastructureDeviceStateFeed>());
        services.AddSingleton<InfrastructureUserLocationFeed>();
        services.AddSingleton<IUserLocationFeed>(sp => sp.GetRequiredService<InfrastructureUserLocationFeed>());
        services.AddSingleton(sp => new Lazy<IUserLocationFeed>(() => sp.GetRequiredService<IUserLocationFeed>()));
        services.AddSingleton<InfrastructureTypedDeviceStateFeed>();
        services.AddSingleton<ITypedDeviceStateFeed>(sp => sp.GetRequiredService<InfrastructureTypedDeviceStateFeed>());
        services.AddSingleton<InfrastructureDeviceEventFeed>();
        services.AddSingleton<IDeviceEventFeed>(sp => sp.GetRequiredService<InfrastructureDeviceEventFeed>());
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.DeviceEventEdgePublisher(
            sp.GetRequiredService<InfrastructureDeviceEventFeed>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.DeviceEventEdgePublisher>>(),
            "Host"));
        services
            .AddOptions<CameraMotionOptions>()
            .Bind(configuration.GetSection(CameraMotionOptions.SectionName))
            .ValidateAnnotations<CameraMotionOptions, CameraMotionOptionsAnnotationsValidator>(CameraMotionOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.IMotionStretchStore>(sp =>
            new Reeve.Infrastructure.Cameras.Motion.RedisMotionStretchStore(sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.ICameraMotionReader>(sp =>
            new Reeve.Infrastructure.Cameras.Motion.RedisCameraMotionReader(sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.IMotionStretchLedger>(sp =>
            new Reeve.Infrastructure.Cameras.Motion.RedisMotionStretchLedger(sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.IMotionCameraCheck, Reeve.Infrastructure.Cameras.Motion.DatabaseMotionCameraCheck>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.IMotionEdgePublisher>(sp =>
            new Reeve.Infrastructure.Cameras.Motion.MotionEdgePublisher(sp.GetRequiredService<Reeve.Infrastructure.Plugins.DeviceEventEdgePublisher>()));
        services.AddSingleton(sp => new Reeve.Infrastructure.Cameras.Motion.MotionStretchCloser(
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionStretchLedger>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionCameraCheck>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionEdgePublisher>(),
            TimeProvider.System,
            sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.Motion.MotionStretchCloser>>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.IMotionStretchOpener>(sp =>
            new Reeve.Infrastructure.Cameras.Motion.MotionStretchOpener(
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionStretchLedger>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.MotionStretchCloser>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionEdgePublisher>(),
                TimeProvider.System,
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.Motion.MotionStretchOpener>>()));
        services.AddHostedService(sp => new Reeve.Infrastructure.Cameras.Motion.MotionStretchProbe(
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.MotionStretchCloser>(),
            TimeProvider.System,
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.Motion.MotionStretchProbe>>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.ICameraMotionGate>(sp => new Reeve.Infrastructure.Cameras.Motion.CameraMotionGate(
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionStretchStore>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionStretchOpener>(),
            TimeProvider.System,
            sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.Motion.CameraMotionGate>>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.Motion.ICameraPtzQuietWindow>(sp => new Reeve.Infrastructure.Cameras.Motion.CameraPtzQuietWindow(
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.Motion.IMotionStretchStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Reeve.Infrastructure.Configuration.CameraMotionOptions>>(),
            TimeProvider.System,
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.Motion.CameraPtzQuietWindow>>()));
        services.AddSingleton<PluginDeviceOwnershipIndex>();
        services.AddSingleton<IPluginDeviceOwnershipIndex>(sp => sp.GetRequiredService<PluginDeviceOwnershipIndex>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.HolderCalls.PluginConnectionLeases>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.HolderCalls.PluginHolderCallBudget>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.HolderCalls.IPluginLeaseHolderLookup>(sp =>
            new Reeve.Infrastructure.Plugins.Cluster.HolderCalls.ClusterSlotLeaseHolderLookup(
                new Lazy<Reeve.Cluster.IClusterSlots>(() => sp.GetRequiredService<Reeve.Cluster.IClusterSlots>())));
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Plugins.Cluster.HolderCalls.PluginHolderCalls>(
            sp, new Lazy<IPluginInstanceManager>(() => sp.GetRequiredService<IPluginInstanceManager>())));
        services.AddHostedService<Reeve.Infrastructure.Plugins.Cluster.HolderCalls.PluginHolderCallRelayHandler>();
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Plugins.Cluster.PoolForward.RemoteWebRtcHostSessions>(
            sp, new Lazy<IPluginInstanceManager>(() => sp.GetRequiredService<IPluginInstanceManager>())));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IForwardHostTargets>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.RemoteWebRtcHostSessions>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IForwardHostTargets, Reeve.Infrastructure.Plugins.Cluster.PoolForward.OAuthRefreshContextHostTarget>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IForwardHostTargets>(sp =>
            ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Plugins.Cluster.PoolForward.ReloadPreviewHostTarget>(
                sp, new Lazy<IPluginInstanceManager>(() => sp.GetRequiredService<IPluginInstanceManager>())));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IForwardHostTargets>(sp =>
            ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Plugins.Cluster.PoolForward.InstanceReloadHostTarget>(
                sp, new Lazy<IPluginInstanceManager>(() => sp.GetRequiredService<IPluginInstanceManager>())));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IRemoteRefreshObserver>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.RemoteWebRtcHostSessions>());
        services.AddHostedService(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.RemoteWebRtcHostSessions>());
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolForwardHost>(
            sp, new Lazy<IPluginInstanceManager>(() => sp.GetRequiredService<IPluginInstanceManager>())));
        services.AddHostedService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolForwardRelayHandler>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IPoolForward, Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolForwardSender>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolTypeForwardHost>();
        services.AddHostedService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolTypeForwardRelayHandler>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IPoolTypeForward, Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolTypeForwardSender>();
        services.AddSingleton<Func<IEnumerable<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IRemoteRefreshObserver>>>(sp =>
            () => sp.GetServices<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IRemoteRefreshObserver>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.RemotePoolInstances>();
        services.AddHostedService(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.RemotePoolInstances>());
        services.AddSingleton(sp =>
            ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Plugins.Cluster.PoolForward.RemotePlugins>(
                sp, (Func<PluginRegistry>)(() => sp.GetRequiredService<PluginRegistry>())));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IRemotePlugins>(sp =>
            new Reeve.Infrastructure.Plugins.Pools.Supervision.CompositeRemotePlugins(
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.RemotePlugins>(),
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Supervision.PooledProxies>()));
        Reeve.Infrastructure.Plugins.Pools.Supervision.PoolSupervisionRegistration.AddPoolSupervision(services);
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolCallbackSessions>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IRemoteRefreshObserver>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolCallbackSessions>());
        services.AddHostedService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolCallbackRelayHandler>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.Feeds.PooledFeedStateReceiver>();
        services.AddSingleton<ISubFacadeWiring, DefaultSubFacadeWiring>();
        services.AddSingleton<IPluginGrantStore, EfPluginGrantStore>();
        services.AddSingleton<IPluginSystemUserResolver, SystemAdminUserResolver>();
        services.AddSingleton<IPluginHostServicesFactory>(sp =>
        {
            var cacheMaxEntries = sp.GetRequiredService<IOptions<Reeve.Infrastructure.Plugins.PluginsOptions>>().Value.CacheMaxEntries;
            return new PluginHostServicesFactory(
                grantStore: sp.GetRequiredService<IPluginGrantStore>(),
                scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
                dataProtectionProvider: sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
                cacheFactory: () => new Reeve.Infrastructure.Plugins.PluginMemoryCache(cacheMaxEntries),
                subFacadeWiring: sp.GetRequiredService<ISubFacadeWiring>(),
                replicaIdentity: sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
                knownSecretRegistry: sp.GetRequiredService<IKnownSecretRegistry>());
        });
        services.AddSingleton<Reeve.Application.Versioning.IAppVersionProvider,
            Reeve.Infrastructure.Versioning.AppVersionProvider>();
        services.Configure<Reeve.Infrastructure.Versioning.CompatibilityOptions>(
            configuration.GetSection(Reeve.Infrastructure.Versioning.CompatibilityOptions.SectionName));
        services.AddScoped<Reeve.Application.Repositories.IRepositoryCredentialStore,
            Reeve.Infrastructure.Repositories.RepositoryCredentialStore>();
        services.Configure<Reeve.Infrastructure.Repositories.RepositoryHostPolicyOptions>(
            configuration.GetSection(Reeve.Infrastructure.Repositories.RepositoryHostPolicyOptions.SectionName));
        services.AddSingleton<Reeve.Infrastructure.Repositories.RepositoryHostPolicy>();
        services.AddSingleton<Reeve.Infrastructure.Repositories.OciRegistryTokenCache>();
        services.AddHttpClient<Reeve.Application.Repositories.IOciArtifactClient,
            Reeve.Infrastructure.Repositories.OciArtifactClient>()
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, tlsSubsystem: "core:oci");
            })
            .AddEgressAttribution("core:oci");
        services.AddScoped<Reeve.Infrastructure.Repositories.ResourceIndexMaterializationService>();
        services.AddScoped<Reeve.Infrastructure.Repositories.ResourceIndexSyncService>();
        services.AddScoped<Reeve.Infrastructure.Repositories.ManagedIndexRows>();
        services.AddSingleton<Reeve.Infrastructure.Repositories.ManagedIndexesSignal>();
        services.AddScoped<Reeve.Application.Repositories.IResourceIndexService,
            Reeve.Infrastructure.Repositories.ResourceIndexService>();
        services.Configure<Reeve.Infrastructure.Repositories.ResourceIndexOptions>(
            configuration.GetSection(Reeve.Infrastructure.Repositories.ResourceIndexOptions.SectionName));
        services.AddReeveJob<Reeve.Infrastructure.Repositories.ResourceIndexSyncJob>(Reeve.Infrastructure.Repositories.ResourceIndexSyncJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginAssemblyPaths,
            Reeve.Infrastructure.Plugins.InstalledAssemblyPaths>();
        services.AddSingleton<PluginInstanceManager>();
        services.AddSingleton<IPluginInstanceManager>(sp => sp.GetRequiredService<PluginInstanceManager>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IWaitingInstanceStarts>(sp => sp.GetRequiredService<PluginInstanceManager>());
        services.AddSingleton<IRunningPluginGrants>(sp => sp.GetRequiredService<PluginInstanceManager>());
        services.AddSingleton<IRunningPluginPools>(sp => sp.GetRequiredService<PluginInstanceManager>());
        services.AddSingleton<IRunningPluginInstances>(sp => sp.GetRequiredService<PluginInstanceManager>());
        services.AddSingleton<IPluginFaultSnapshot>(sp => sp.GetRequiredService<PluginInstanceManager>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginStartupState>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IOutputPluginsByType>(sp => sp.GetRequiredService<PluginInstanceManager>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginArtifactBootReconciler>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginInstallationRecords,
            Reeve.Infrastructure.Plugins.EfPluginInstallationRecords>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginOrphanArtifactBootReporter>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginStoredArtifactPopulator>(
            sp => new Reeve.Infrastructure.Plugins.ScopedStoredArtifactPopulator(sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginArtifactStoreReconciler>();
        services.AddReeveUnit<Reeve.Infrastructure.Cluster.OwnedUnits.PluginArtifactStoreOwnedUnit>(
            Reeve.Infrastructure.Cluster.OwnedUnits.PluginArtifactStoreOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddSingleton<PluginGrantReconciler>();
        services.AddSingleton<IPluginInstanceRowStore, GenerationPluginInstanceRowStore>();
        services.AddSingleton<IPluginInstanceRowReconciler, PluginInstanceRowReconciler>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.IPluginGenerationGuard, Reeve.Infrastructure.Plugins.Cluster.PluginGenerationGuard>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.IPluginInstanceStarter>(sp => sp.GetRequiredService<PluginInstanceManager>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.IPluginInstanceConvergence, Reeve.Infrastructure.Plugins.Cluster.PluginInstanceConvergence>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.IPluginGrantConvergence, Reeve.Infrastructure.Plugins.Cluster.PluginGrantConvergence>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.IPluginPoolAssignmentConvergence, Reeve.Infrastructure.Plugins.Cluster.PluginPoolAssignmentConvergence>();
        services.AddOptions<Reeve.Infrastructure.Plugins.Pools.PluginPoolsOptions>()
            .Bind(configuration.GetSection(Reeve.Infrastructure.Plugins.Pools.PluginPoolsOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<Reeve.Infrastructure.Plugins.Pools.PluginPoolsOptions>, Reeve.Infrastructure.Plugins.Pools.PluginPoolsOptionsValidator>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostRule, Reeve.Infrastructure.Plugins.Pools.PoolHostRule>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostRefusals>(sp => new Reeve.Infrastructure.Plugins.Pools.PoolHostRefusals(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolHostRule>(),
            sp.GetRequiredService<Reeve.Application.ReplicaStatus.IPoolHostTable>,
            sp.GetRequiredService<Reeve.Cluster.IClusterGenerations>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.ReplicaProcessIdentity>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolAssignments, Reeve.Infrastructure.Plugins.Pools.PoolAssignments>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.PoolReplicaDirectory>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolReplicas>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PoolReplicaDirectory>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolPublications>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PoolReplicaDirectory>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolPresence>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PoolReplicaDirectory>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.HostStartMoment>();
        services.AddHostedService(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.HostStartMoment>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.PoolAbsenceRule>();
        services.AddSingleton(_ => new Reeve.Infrastructure.Plugins.Pools.PoolMetrics());
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.Pools.PoolSessionHost(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PoolReplicaDirectory>(),
            sp.GetServices<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.Pools.External.PoolHostSlots(
            new Lazy<Reeve.Cluster.IClusterSlots>(() => sp.GetRequiredService<Reeve.Cluster.IClusterSlots>()),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Plugins.Pools.PluginPoolsOptions>>(),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Cluster.Mutex.ClusterMutexOptions>>(),
            sp.GetRequiredService<IOptions<Reeve.Cluster.ClusterOptions>>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.Pools.External.PoolHostSlots>>()));
        services.AddClusterKeyedResource<Reeve.Infrastructure.Plugins.Pools.External.PoolHostUnit>(
            Reeve.Infrastructure.Plugins.Pools.External.PoolHostUnit.Kind,
            options =>
            {
                options.Policy = Reeve.Cluster.AdoptionPolicy.None;
                options.Eligibility = Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere;
            });
        services.AddClusterAskHandler<Reeve.Infrastructure.Cluster.Ask.ReeveMemberAskDispatcher>(
            Reeve.Infrastructure.Plugins.Pools.External.PoolHostUnit.Kind);
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.External.ExternalPoolSessions>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.External.IExternalPoolSessions>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.External.ExternalPoolSessions>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.External.PoolHandshakeRateLimiter>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.Pools.PoolCalls(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolReplicas>));
        services.AddSingleton(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PoolCalls>().Failures);
        services.AddPooledInstances();
        Reeve.Infrastructure.Plugins.Pools.Leases.PoolLeaseRegistration.AddPoolLeases(services);
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledPluginTypes>(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginTypes(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginRegistry>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Catalogue.NativePluginCatalogue>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginFactories>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledCallBudgets>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.BaselineHostEndpoints>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.BaselineHostEndpoints>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints, Reeve.Infrastructure.Plugins.Pools.Pooled.DeviceHostEndpoints>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints, Reeve.Infrastructure.Plugins.Pools.Pooled.DataHostEndpoints>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints>(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.WorkloadHostEndpoints(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.HostEndpoints>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolHostRule>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints, Reeve.Infrastructure.Plugins.Pools.Pooled.PeerHostEndpoints>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints, Reeve.Infrastructure.Plugins.Pools.Pooled.Metrics.PooledPluginMeters>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Files.PoolFileOffers>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Files.IPoolFileOffers>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Files.PoolFileOffers>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints, Reeve.Infrastructure.Plugins.Pools.Files.PluginFilesHostEndpoints>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IInstanceSpecSource>(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledInstanceSpecs(
            () => sp.GetRequiredService<PluginInstanceManager>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.ManagerSpecRows(() => sp.GetRequiredService<PluginInstanceManager>()),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledBindings>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Envelope.PoolHostObservers>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolAssignments>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeJudge>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledInstanceSpecs>>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolHostEndpoints>(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.InstanceSpecHostEndpoints(sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IInstanceSpecSource>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledBindingCleanup, Reeve.Infrastructure.Plugins.Pools.Pooled.OAuthRefreshContextCleanup>();
        Reeve.Infrastructure.Plugins.Pools.Egress.PoolEgressRegistration.AddPoolEgress(services);
        Reeve.Infrastructure.Plugins.Pools.Pooled.PoolStreamsRegistration.AddPoolStreams(services);
        services.AddPluginPoolHostedServices();
        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Plugins.Pools.External.PoolHostKeys>(
            sp, new Lazy<Reeve.Cluster.IKeyedResources>(() => sp.GetRequiredService<Reeve.Cluster.IKeyedResources>()), sp.GetRequiredService<TimeProvider>()));
        services.AddHostedService<Reeve.Infrastructure.Plugins.PluginInstanceRecoveryHostedService>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginInstanceOutageRecorder>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPoolLossOutage>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstanceOutageRecorder>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginInstanceOutageDrain>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstanceOutageRecorder>());
        services.AddHostedService(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstanceOutageRecorder>());

        services.AddReeveTenureUnit<Reeve.Infrastructure.Cluster.OwnedUnits.MatterBridgeLinkOwnedUnit>(
            Reeve.Infrastructure.Cluster.OwnedUnits.MatterBridgeLinkOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeLinkGate>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.OwnedUnits.MatterBridgeLinkOwnedUnit>());
        services.AddClusterAskHandler<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeLinkAskHandler>(
            Reeve.Infrastructure.Cluster.OwnedUnits.MatterBridgeLinkOwnedUnit.Key);
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeSessionChannel,
            Reeve.Infrastructure.Integrations.MatterBridge.WorkloadRegistryMatterBridgeSessionChannel>();
        services.AddKeyedSingleton<TimeProvider>("matter-bridge-reconcile", TimeProvider.System);
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeStateSignal>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeLiveStateReader,
            Reeve.Infrastructure.Integrations.MatterBridge.EfMatterBridgeLiveStateReader>();
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeIntegrationHost>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>());
        services.AddSingleton<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeSessionInbound>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>());
        services.AddHostedService(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeIntegrationHost>());

        services.AddSingleton<PluginAssemblyChangeStore>();
        services.AddSingleton<IPluginAssemblyChangeStore>(sp => sp.GetRequiredService<PluginAssemblyChangeStore>());
        services.AddHostedService<PluginAssemblyWatcher>();

        services.AddSsrfGuardOptions(configuration);
        services.AddSingleton<Reeve.Infrastructure.Security.EgressAllowlistProvider>();
        services.AddSingleton<Reeve.Infrastructure.Security.IEgressAllowlistProvider>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Security.EgressAllowlistProvider>());
        services.AddSingleton<SsrfGuard>();
        services.AddSingleton<Reeve.Infrastructure.Household.Reconciling.HomeConfigProvider>();

        services.AddSingleton(sp => new OidcSigningKeyRefetchGate(sp.GetRequiredService<TimeProvider>()));
        services.AddOidcBackchannelClient();

        services.AddHttpClient("workflow-http-request")
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, allowAutoRedirect: false, tlsSubsystem: "core:workflow-http");
            })
            .AddHttpMessageHandler<Reeve.Egress.SafeRedirectHandler>();

        services.AddHttpClient(Reeve.Infrastructure.Security.SsrfGuard.NotificationWebhookClientName)
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, tlsSubsystem: "core:webhook");
            })
            .AddEgressAttribution("core:webhook")
            .ConfigureHttpClient((sp, client) =>
            {
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                client.Timeout = opts.RequestTimeout;
            });

        services.AddHttpClient(Reeve.PluginAbstractions.PluginHttpClientNames.GuardedEgress)
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, allowAutoRedirect: false, tlsSubsystem: "core:guarded-egress");
            })
            .AddHttpMessageHandler<Reeve.Egress.SafeRedirectHandler>()
            .ConfigureHttpClient((sp, client) =>
            {
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                client.Timeout = opts.RequestTimeout;
            });

        services.AddScoped<Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder,
            Reeve.Infrastructure.Plugins.WorkflowHttpCallRecorder>();
        services.AddScoped<ReeveWorkflow.Core.Hosting.IWorkflowRunLogContributor>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder>());

        services.AddScoped<ReeveDatabaseInitializer>();
        services.AddScoped<DataProtectionKeyBootstrapper>();
        services.AddScoped<DemoSeed>();
        services.AddScoped<Reeve.Infrastructure.Persistence.SeedData.DemoContent.DemoContentBuilder>();
        services.AddScoped<Reeve.Infrastructure.Plugins.IDemoContentSeeder, Reeve.Infrastructure.Plugins.VirtualDevicesDemoContentSeeder>();
        services.AddScoped<Reeve.Infrastructure.Plugins.IDemoWorkloadPreflight, Reeve.Infrastructure.Plugins.DemoWorkloadPreflight>();
        services.AddScoped<Reeve.Infrastructure.Plugins.IDemoContentPreflight, Reeve.Infrastructure.Plugins.DemoContentPreflight>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IDemoContentSeedRuns, Reeve.Infrastructure.Plugins.DemoContentSeedRuns>();
        services.AddReeveUnit<Reeve.Infrastructure.Plugins.DemoContentSeedOwnedUnit>(
            Reeve.Infrastructure.Plugins.DemoContentSeedRuns.Kind, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddClusterCommandHandler<Reeve.Infrastructure.Plugins.DemoContentSeedCommandHandler>(
            Reeve.Infrastructure.Plugins.DemoContentSeedRuns.Kind, Reeve.Cluster.InDoubtPolicy.ReRun);
        services.AddHostedService<Reeve.Infrastructure.Plugins.DemoModeContentHostedService>();
        services.AddSingleton<IBootLockProvider, BootLock>();
        services.AddScoped<IPasswordHasher, Pbkdf2PasswordHasher>();
        services.AddSingleton<Reeve.Application.Abstractions.IPasswordPolicyValidator, Reeve.Infrastructure.Authentication.PasswordPolicyValidator>();
        services.AddSingleton<ISystemClock, SystemClock>();
        services.AddSingleton<ITokenService, JwtTokenService>();
        services.AddScoped<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator,
            Reeve.Infrastructure.Integrations.EfInstanceConfigWriteCoordinator>();
        services.AddScoped<IntegrationSettingsStore>();
        services.AddScoped<Reeve.Infrastructure.Cluster.IConfigChangeWriter, Reeve.Infrastructure.Cluster.EfConfigChangeWriter>();
        services.AddScoped<IIntegrationSettingsStore, ResolvedIntegrationSettingsStore>();
        services.AddScoped<IInstanceConfigReader>(sp => sp.GetRequiredService<IntegrationSettingsStore>());
        services.AddScoped<IInstanceConfigWriter>(sp => sp.GetRequiredService<IntegrationSettingsStore>());

        services.AddSingleton<ObjectStorageEncryptor>();
        services.AddSingleton<BackendCapReader>();
        services.AddScoped<DatabaseObjectStorageBackend>();
        services.AddKeyedScoped<IObjectStorageBackend>("db", (sp, _) => sp.GetRequiredService<DatabaseObjectStorageBackend>());

        services.AddSingleton<ObjectStorageProviderCatalog>();
        services.AddSingleton<ManagedObjectStorageApplier>();
        services.AddSingleton<IS3ClientFactory, DefaultS3ClientFactory>();
        services.AddSingleton<ObjectStorageBackendRegistry>();

        services.AddSingleton<MigrationStatusCache>();

        services.AddScoped<IObjectStorageBackendResolver>(sp => new ObjectStorageBackendResolver(
            sp,
            sp.GetRequiredService<MigrationStatusCache>(),
            sp.GetRequiredService<ObjectStorageBackendRegistry>()));

        services.AddSingleton<IObjectStorageBackendCapProvider>(sp =>
            new RegisteredBackendCapProvider(sp.GetRequiredService<BackendCapReader>(), sp.GetRequiredService<ObjectStorageProviderCatalog>()));

        services.AddScoped<IObjectStorageGate, ObjectStorageGate>();
        services.AddScoped<IObjectStorageProvider, ObjectStorageProvider>();

        services.AddKeyedScoped<IObjectStorage>("core:discovery",
            (sp, _) => sp.GetRequiredService<IObjectStorageProvider>().ForCore("discovery"));

        services.AddPluginArtifactStore();

        services.AddSingleton<IMigrationFence, LibraryMigrationFence>();
        services.AddSingleton<ObjectStorageMigrationEngine>();
        services.AddReeveJob<ObjectStorageMigrationJob>(ObjectStorageMigrationJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddSingleton<ObjectStorageMigrationHostedService>();
        services.AddHostedService(sp => sp.GetRequiredService<ObjectStorageMigrationHostedService>());

        services.AddScoped<IObjectStorageAdministrationService, ObjectStorageAdministrationService>();

        services.AddSingleton<RuntimeSettingsEncryptor>();
        services.AddScoped<IRuntimeSettingsStore, RuntimeSettingsStore>();

        services.AddSingleton<LoginAttemptGate>();
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<IPersonalAccessTokenService, PersonalAccessTokenService>();
        services.AddScoped<Reeve.Infrastructure.Workloads.IPluginReleaseManifests,
            Reeve.Infrastructure.Workloads.EfPluginReleaseManifests>();
        services.AddScoped<Reeve.Infrastructure.Workloads.IRegistryCredentialCandidates,
            Reeve.Infrastructure.Workloads.EfRegistryCredentialCandidates>();
        services.AddSingleton<IValidateOptions<Reeve.Infrastructure.Configuration.TlsOptions>,
            Reeve.Infrastructure.Configuration.TlsOptionsValidator>();
        services.AddOptions<Reeve.Infrastructure.Configuration.TlsOptions>().ValidateOnStart();
    }

    private static void RegisterWorkloadHost(IServiceCollection services, IConfiguration configuration, string boundConnectionString, IOwnershipCoordinationMode ownershipCoordinationMode)
    {
        services.AddSingleton<Reeve.Infrastructure.Workloads.WorkloadDiagnosticsSinkFactory>();
        services.AddSingleton<Reeve.Infrastructure.Applications.IApplicationTypeCatalog, Reeve.Infrastructure.Applications.ApplicationTypeCatalog>();
        services.AddSingleton<Reeve.Infrastructure.Applications.IApplicationWorkloadLocator, Reeve.Infrastructure.Applications.ApplicationWorkloadLocator>();
        services.AddScoped<Reeve.Infrastructure.Applications.IPluginPoolWorkloads, Reeve.Infrastructure.Applications.PluginPoolWorkloads>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.External.PoolTokenProtector>();
        services.PostConfigure<Reeve.Workloads.Abstractions.Domain.DesiredSpec.ProductImageOptions>(
            Reeve.Infrastructure.Applications.ApplicationProductImages.Apply);
        services.AddScoped<Reeve.Infrastructure.Applications.ApplicationManifestSource>();
        services.AddScoped<Reeve.Infrastructure.Applications.IApplicationConsentEnforcer, Reeve.Infrastructure.Applications.ApplicationConsentEnforcer>();
        services.AddScoped<Reeve.Infrastructure.Applications.IWorkloadApplicationService, Reeve.Infrastructure.Applications.WorkloadApplicationService>();
        services.AddSingleton<Reeve.Infrastructure.Applications.PluginPoolFollower>();
        services.AddReeveUnit<Reeve.Infrastructure.Cluster.OwnedUnits.PluginPoolFollowerOwnedUnit>(
            Reeve.Infrastructure.Cluster.OwnedUnits.PluginPoolFollowerOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddScoped<Reeve.Infrastructure.Workloads.ReeveWorkloadModuleManifestSource>();
        var workloads = services
            .AddReeveWorkloads(configuration, ports => ports
                .Use<Reeve.Workloads.Abstractions.Providers.IWorkloadParameterReferenceResolver,
                    Reeve.Infrastructure.Secrets.WorkloadParameterReferenceResolver>(ServiceLifetime.Singleton)
                .Use<Reeve.Workloads.Abstractions.IWorkloadOrchestratorSettingsSource>(
                    sp => sp.GetRequiredService<Reeve.Infrastructure.Workloads.Managed.ManagedWorkloadSettingsSource>(), ServiceLifetime.Singleton)

                .Use<Reeve.Workloads.Abstractions.IWorkloadGroupManifestSource>(
                    sp => new Reeve.Infrastructure.Applications.RoutedWorkloadGroupManifestSource(
                        sp.GetRequiredService<Reeve.Infrastructure.Applications.IApplicationTypeCatalog>(),
                        sp.GetRequiredService<Reeve.Infrastructure.Applications.ApplicationManifestSource>(),
                        sp.GetRequiredService<Reeve.Infrastructure.Workloads.ReeveWorkloadModuleManifestSource>()),
                    ServiceLifetime.Scoped)
                .Use<Reeve.Workloads.Abstractions.IWorkloadHostBootstrapSource,
                    Reeve.Infrastructure.Workloads.HostBootstrap.ReeveWorkloadHostBootstrapSource>(ServiceLifetime.Scoped)

                .Use<Reeve.Workloads.Abstractions.IWorkloadClusterBus,
                    Reeve.Infrastructure.Workloads.WorkloadClusterBus>(ServiceLifetime.Singleton)
                .Use<Reeve.Workloads.Abstractions.IWorkloadLockProvider,
                    Reeve.Infrastructure.Workloads.WorkloadLockProvider>(ServiceLifetime.Singleton)
                .Use<Reeve.Workloads.Abstractions.IWorkloadLeaderElection,
                    Reeve.Infrastructure.Workloads.WorkloadLeaderElection>(ServiceLifetime.Singleton)

                .UseReeveSessionSeams()

                .Use<Reeve.Workloads.Abstractions.IWorkloadCredentialPort,
                    Reeve.Infrastructure.Workloads.WorkloadCredentialPort>(ServiceLifetime.Scoped)
                .Use<Reeve.Workloads.Abstractions.Providers.IWorkloadImageRegistryCredentialResolver,
                    Reeve.Infrastructure.Workloads.WorkloadImageRegistryCredentialResolver>(ServiceLifetime.Scoped)
                .Use<Reeve.Workloads.Abstractions.IWorkloadAuditSink,
                    Reeve.Infrastructure.Workloads.WorkloadAuditSink>(ServiceLifetime.Scoped)
                .Use<Reeve.Workloads.Abstractions.IWorkloadDeviceGroupSource,
                    Reeve.Infrastructure.Workloads.NodeHardwareInventoryDeviceGroupSource>(ServiceLifetime.Scoped)
                .UseExisting<Reeve.Workloads.Abstractions.IWorkloadDiagnosticsSinkFactory,
                    Reeve.Infrastructure.Workloads.WorkloadDiagnosticsSinkFactory>(ServiceLifetime.Singleton)
                .UseExisting<Reeve.Application.Alerts.IPluginRollAlertClearer,
                    Reeve.Infrastructure.Workloads.WorkloadDiagnosticsSinkFactory>(ServiceLifetime.Singleton)
                .Use<Reeve.Workloads.Abstractions.IWorkloadDiagnosticsAnnouncer,
                    Reeve.Infrastructure.Workloads.WorkloadDiagnosticsAnnouncer>(ServiceLifetime.Singleton)
                .Use<Reeve.Workloads.Abstractions.IWorkloadActorAccessor>(
                    sp => sp.GetService<Reeve.Application.Authorization.ICurrentUserAccessor>() is { } currentUser
                        ? new Reeve.Infrastructure.Workloads.WorkloadActorAccessor(currentUser)
                        : new Reeve.Workloads.Abstractions.NoWorkloadActorAccessor(),
                    ServiceLifetime.Scoped))
            .AddEngine()
            .AddEntityFrameworkStores(options => options.UseNpgsql(
                boundConnectionString,
                npgsql => npgsql.CommandTimeout(configuration.GetValue<int?>(CommandTimeoutConfigKey) ?? 30)))
            .AddDockerProvider()
            .AddKubernetesProvider()
            .AddManualProvider();

        if (ownershipCoordinationMode.IsClustered)
        {
            services.RemoveDockerAutoDetect();
        }

        services.AddManagedWorkloadSettings(configuration);

        services.AddScoped<Reeve.Infrastructure.Workloads.HostBootstrap.WorkloadSettingsWriteLock>();
        services.AddScoped<Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsWriteScope>();
        services.AddScoped<Reeve.Infrastructure.Workloads.HostSettings.IWorkloadSettingsStore,
            Reeve.Infrastructure.Workloads.HostSettings.WorkloadSettingsStore>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.HostSettings.WorkloadSecretProtection>();
        services.AddScoped<
            Reeve.Infrastructure.Workloads.HostBootstrap.IWorkloadOrchestratorSettingsWriter,
            Reeve.Infrastructure.Workloads.HostBootstrap.WorkloadOrchestratorSettingsWriter>();

        services.AddScoped<Reeve.Application.Workloads.IWorkloadTokenService, Reeve.Infrastructure.Workloads.WorkloadTokenService>();

        services.AddHostedService(sp =>
            new Reeve.Infrastructure.Automations.SuspensionGaugeInitializer(
                sp.GetRequiredService<Reeve.Application.Telemetry.DomainMetrics>(),
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Automations.SuspensionGaugeInitializer>>()));

        services.AddSingleton<Reeve.Application.Telemetry.WorkloadMetrics>();
        services.AddHostedService(sp =>
            new Reeve.Infrastructure.Workloads.WorkloadMetricsInitializer(
                sp.GetRequiredService<Reeve.Application.Telemetry.WorkloadMetrics>(),
                sp.GetRequiredService<IServiceScopeFactory>()));

        services.AddSingleton<IValidateOptions<Reeve.Infrastructure.Workloads.Gateway.WorkloadGatewayOptions>,
            Reeve.Infrastructure.Workloads.Gateway.WorkloadGatewayOptionsValidator>();
        services
            .AddOptions<Reeve.Infrastructure.Workloads.Gateway.WorkloadGatewayOptions>()
            .BindConfiguration(Reeve.Infrastructure.Workloads.Gateway.WorkloadGatewayOptions.SectionName)
            .ValidateAnnotations<Reeve.Infrastructure.Workloads.Gateway.WorkloadGatewayOptions, Reeve.Infrastructure.Workloads.Gateway.WorkloadGatewayOptionsAnnotationsValidator>(Reeve.Infrastructure.Workloads.Gateway.WorkloadGatewayOptions.SectionName)
            .ValidateOnStart();
        Reeve.Infrastructure.Workloads.HostBootstrap.GatewayEndpointOptionsRegistration.AddGatewayEndpointOptions(services, configuration);
        services.AddSingleton<Reeve.Infrastructure.Workloads.HostBootstrap.IGatewayUpgradeProbe,
            Reeve.Infrastructure.Workloads.HostBootstrap.ClientWebSocketGatewayUpgradeProbe>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.HostBootstrap.ManualGatewayProbe>();
        services.AddSingleton<IValidateOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>,
            Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptionsValidator>();
        services
            .AddOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>()
            .BindConfiguration(Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions.SectionName)
            .ValidateAnnotations<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions, Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptionsAnnotationsValidator>(Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions.SectionName)
            .ValidateOnStart();
        Reeve.Infrastructure.Workloads.PluginRoll.PluginRollOptionsRegistration.AddPluginRollOptions(services);
        services.AddSingleton<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollFleetConfiguration>();
        services.AddHostedService(sp => sp.GetRequiredService<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollFleetConfiguration>());
        services.AddSingleton<Reeve.Application.Abstractions.IPluginRollFleetGate>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollFleetConfiguration>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollTurns,
            Reeve.Infrastructure.Workloads.PluginRoll.PostgresPluginRollTurns>();
        services.AddScoped<Reeve.Application.Workloads.IPluginRollActions,
            Reeve.Infrastructure.Workloads.PluginRoll.PluginRollActions>();
        services.AddSingleton(new Reeve.Infrastructure.Workloads.PluginRoll.PluginRollMonotonicClock(TimeProvider.System));
        services.AddSingleton<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollFenceCheck,
            Reeve.Infrastructure.Workloads.PluginRoll.PluginRollFenceCheck>();
        services.AddSingleton<Reeve.Application.Telemetry.ObservationMetrics>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationRedisConnection>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore(
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationRedisConnection>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationDispatchGate>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationOptInResolver,
            Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationOptInResolver>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationShareProvider(
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>(),
            sp.GetRequiredService<Reeve.Cluster.IClusterStatus>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode>(),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationShareProvider>>(),
            sp.GetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()?.ApplicationStopping ?? default));
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationLocalSessions(
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationAppendHints(
            sp.GetRequiredService<Reeve.Application.Abstractions.IClusterBus>(),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationAppendHints>>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationSessionFactory>(sp =>
            new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationSessionFactory(
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode>(),
                sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationLocalSessions>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILoggerFactory>(),
                () => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReplicationServices(
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationShareProvider>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationDispatchGate>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationOptInResolver>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReaders>(),
                    sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationAppendHints>())));
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationFollowSet(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.IPluginDataFrameRouter>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationOptInResolver>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationLocalSessions>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationDispatchGate>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
            sp.GetRequiredService<ILoggerFactory>()));
        services.AddSingleton(sp => new Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService(
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationFollowSet>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationShareProvider>(),
            sp.GetRequiredService<Reeve.Application.Abstractions.IClusterBus>(),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.ObservationMetrics>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService>>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReaders>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReaderViews>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService>());
        services.AddSingleton(sp => new Reeve.Infrastructure.HealthChecks.ObservationReplicationHealthCheck(
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode>(),
            sp.GetRequiredService<IOptions<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationReplicationOptions>>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationShareProvider>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationLocalSessions>(),
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService>(),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.IWorkloadObservationViews>(sp =>
            new Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationViews(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReplicationMode>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
                () => sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IObservationReaderViews>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.RedisObservationStore>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationLocalSessions>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationViews>>(),
                pluginInstanceId => sp.GetRequiredService<IPluginInstanceManager>().IsSingleCopy(pluginInstanceId)));
        services.AddScoped<Reeve.Application.Workloads.IWorkloadObservationDiagnostics>(sp =>
            new Reeve.Infrastructure.Workloads.Gateway.Observation.WorkloadObservationDiagnostics(
                sp.GetRequiredService<ReeveDbContext>(),
                sp.GetRequiredService<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
                sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.IWorkloadObservationViews>()));
        services.AddHostedService(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationReaderService>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadHandshakeRateLimiter, Reeve.Infrastructure.Workloads.Gateway.WorkloadHandshakeRateLimiter>();

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.WorkloadRegistrationFence>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadRegistrationFence>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.WorkloadRegistrationFence>());

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadCommandAwaiter,
            Reeve.Infrastructure.Workloads.Gateway.InProcessWorkloadCommandAwaiter>();

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadPresenceStore>(sp =>
            new Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadPresenceStore(
                new Lazy<StackExchange.Redis.IConnectionMultiplexer>(
                    () => sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadPresenceStore>>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.IWorkloadPresenceStore>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadPresenceStore>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.IWorkloadPresenceNotifier,
            Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadPresenceNotifier>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadPresenceSweeper>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.AdapterSessionManifestMemo>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Gateway.IAdapterSessionPresence, Reeve.Infrastructure.Workloads.Gateway.AdapterSessionPresence>();
        services.AddScoped<Reeve.Infrastructure.Devices.SessionLossReader>();
        services.AddScoped<Reeve.Infrastructure.Devices.DeviceAttentionReader>();
        services.AddScoped<Reeve.Infrastructure.Plugins.IPluginHealthView, Reeve.Infrastructure.Plugins.PluginHealthView>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Gateway.Cluster.IPluginInstanceRoster, Reeve.Infrastructure.Workloads.Gateway.Cluster.EfPluginInstanceRoster>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.ISessionOutagePass, Reeve.Infrastructure.Workloads.Gateway.Cluster.SessionOutagePass>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Gateway.Cluster.IWorkloadCommandStore,
            Reeve.Infrastructure.Workloads.Gateway.Cluster.EfWorkloadCommandStore>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadSessionRegistry>();

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadSessionRegistry>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionTerminator>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadSessionRegistry>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadLocalSessionEvacuator>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadSessionRegistry>());

        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginReloadGuard,
            Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionReloadGuard>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Cluster.IWorkloadCommandResponseHandler>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.RedisWorkloadSessionRegistry>());

        services.AddReeveUnit<Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadPresenceSweepOwnedUnit>(
            Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadPresenceSweepOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationSweeper>();
        services.AddReeveUnit<Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationSweepOwnedUnit>(
            Reeve.Infrastructure.Workloads.Gateway.Observation.ObservationSweepOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services.AddHostedService<Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadSessionClusterListener>();

        services.AddHostedService<Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadSessionReconcileService>();

        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.WorkloadDeviceIngestionResolver>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadDeviceIngestionResolver>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.WorkloadDeviceIngestionResolver>());
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.LoggingWorkloadSessionSink>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IPluginDataFrameRouter, Reeve.Infrastructure.Workloads.Gateway.PluginDataFrameRouter>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.DevicePipelineWorkloadSessionSink>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionSink>(sp =>
            new Reeve.Infrastructure.Workloads.Gateway.MatterBridgeSessionSink(
                new Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadCommandResponseSink(
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.DevicePipelineWorkloadSessionSink>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.Cluster.IWorkloadCommandResponseHandler>(),
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.IWorkloadCommandAwaiter>(),
                    sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadCommandResponseSink>>()),
                sp.GetRequiredService<Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeSessionInbound>(),
                sp.GetRequiredService<Reeve.Infrastructure.Applications.IApplicationWorkloadLocator>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Workloads.Gateway.MatterBridgeSessionSink>>()));
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.KnownWorkloadInstanceIds>();
        services.AddSingleton<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsPruner,
            Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionDiagnosticsPruner>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionDiagnosticsStore>();
        services.AddSingleton<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsRecorder>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionDiagnosticsStore>());
        services.AddSingleton<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsReader>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionDiagnosticsStore>());

        services.AddScoped<Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore,
            Reeve.Infrastructure.Workloads.Consent.GrantDeploymentConsentStore>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentEnforcer,
            Reeve.Infrastructure.Workloads.Consent.WorkloadConsentEnforcer>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Consent.IWorkloadConsentRenewalService,
            Reeve.Infrastructure.Workloads.Consent.WorkloadConsentRenewalService>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder,
            Reeve.Infrastructure.Workloads.Consent.AttachmentPinBuilder>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Consent.IPinnedNetworkDriftReader,
            Reeve.Infrastructure.Workloads.Consent.PinnedNetworkDriftReader>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Consent.IWorkloadParameterEditGate,
            Reeve.Infrastructure.Workloads.Consent.WorkloadParameterEditGate>();
        services.AddScoped<Reeve.Infrastructure.Secrets.IWorkloadStoredSecretBinder,
            Reeve.Infrastructure.Secrets.WorkloadStoredSecretBinder>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Update.IDeploymentPermitContributor,
            Reeve.Infrastructure.Workloads.Update.ProtocolDeploymentPermitContributor>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Update.IWorkloadUpdateReviewService,
            Reeve.Infrastructure.Workloads.Update.WorkloadUpdateReviewService>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Update.IWorkloadAutoUpdateParkStore,
            Reeve.Infrastructure.Workloads.Update.WorkloadAutoUpdateParkStore>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollCensus>(sp =>
            ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollCensus>(sp, TimeProvider.System));
        services.AddScoped<Reeve.Application.Workloads.IWorkloadSessionResyncRequester, Reeve.Infrastructure.Workloads.Gateway.WorkloadSessionResyncRequester>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IRemoteRefreshObserver>(sp =>
            ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Plugins.Cluster.PoolForward.RemoteStartResync>(
                sp, new Lazy<IPluginInstanceManager>(() => sp.GetRequiredService<IPluginInstanceManager>())));

        services.AddScoped<Reeve.Application.Workloads.IWorkloadSelfConfigService, Reeve.Infrastructure.Workloads.WorkloadSelfConfigService>();

        services.AddScoped<Reeve.Infrastructure.Workloads.IWorkloadSelfDiscoveryIngestService,
            Reeve.Infrastructure.Workloads.WorkloadSelfDiscoveryIngestService>();

        services.Configure<Reeve.Infrastructure.Workloads.HostBootstrap.WorkloadStorageClassSeedOptions>(
            configuration.GetSection(Reeve.Infrastructure.Workloads.HostBootstrap.WorkloadStorageClassSeedOptions.SectionName));
        services.AddReeveJob<Reeve.Infrastructure.Workloads.HostBootstrap.WorkloadStorageClassSeedJob>(
            Reeve.Infrastructure.Workloads.HostBootstrap.WorkloadStorageClassSeedJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);

        services.Configure<Reeve.Infrastructure.Plugins.Workloads.WorkloadOrphanSweepOptions>(
            configuration.GetSection(Reeve.Infrastructure.Plugins.Workloads.WorkloadOrphanSweepOptions.SectionName));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Workloads.WorkloadOrphanSweepState>();
        services.AddScoped<Reeve.Infrastructure.Plugins.Workloads.WorkloadOrphanSweep>();
        services.AddReeveUnit<Reeve.Infrastructure.Plugins.Workloads.WorkloadOrphanSweepOwnedUnit>(
            Reeve.Infrastructure.Plugins.Workloads.WorkloadOrphanSweepOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddHostedService<Reeve.Infrastructure.Workloads.Gateway.Cluster.WorkloadPresenceReconcileBridge>();

        services.AddSingleton<Reeve.Infrastructure.Workloads.ModuleSwap.IModuleSwapCoordinator>(sp =>
            ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Workloads.ModuleSwap.ModuleSwapCoordinator>(
                sp, TimeProvider.System));
        services.AddSingleton<Reeve.Pipeline.IStage<Reeve.Workloads.Abstractions.Update.WorkloadUpdateStageContext>>(sp =>
            ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Workloads.ModuleSwap.PluginRollStage>(
                sp,
                new Lazy<Reeve.Infrastructure.Workloads.ModuleSwap.IModuleSwapCoordinator>(
                    sp.GetRequiredService<Reeve.Infrastructure.Workloads.ModuleSwap.IModuleSwapCoordinator>)));
        services.AddSingleton(sp => ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Workloads.ModuleSwap.ModuleSwapReporter>(
            sp, TimeProvider.System));
        services.AddSingleton<Reeve.Infrastructure.Workloads.ModuleSwap.IModuleSwapReporter>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.ModuleSwap.ModuleSwapReporter>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Runtime.IPluginRuntimeState>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.ModuleSwap.ModuleSwapReporter>());
        services.AddHostedService<Reeve.Infrastructure.Workloads.ModuleSwap.ModuleSwapBootAnnouncer>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.ModuleSwap.PluginReplicaOutcomes>();
        services.AddSingleton<Reeve.Application.Workflows.IPluginBlockTypeIds>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Workloads.ModuleSwap.PluginReplicaOutcomes>());

        services.AddScoped<Reeve.Workloads.Abstractions.Preview.IWorkloadReleaseManifestSource, Reeve.Infrastructure.Workloads.Preview.DbWorkloadReleaseManifestSource>();
        services.AddScoped<Reeve.Infrastructure.Workloads.Preview.IWorkloadInstallPreviewService, Reeve.Infrastructure.Workloads.Preview.WorkloadInstallPreviewService>();

        workloads.ValidateHostPorts();

        services.AddSingleton(new Reeve.Infrastructure.Workloads.WorkloadDefaultedPortsReport
        {
            Defaulted = [.. workloads.DefaultedPorts],
            OnLibraryDefaults = workloads.FindHostPortsOnLibraryDefaults(),
        });
        services.AddHostedService<Reeve.Infrastructure.Workloads.WorkloadDefaultedPortsLogger>();
    }

    private static void RegisterApplicationServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<Reeve.Application.Authorization.IPatScopeValidator, Reeve.Application.Authorization.PatScopeValidator>();
        services.AddScoped<Reeve.Application.Authorization.IPatScopeDeviceLookup, Reeve.Infrastructure.Authorization.PatScopeDeviceLookup>();
        services.AddScoped<Reeve.Application.Authorization.IPatScopeFilter, Reeve.Infrastructure.Authorization.PatScopeFilter>();
        services.AddScoped<ITotpService, TotpService>();
        services.AddScoped<IBackupCodeService, BackupCodeService>();
        services.AddSingleton<ITotpResetTokenService, RedisTotpResetTokenService>();
        services.AddSingleton<TotpSecretEncryptor>();

        services.AddSingleton<ITotpChallengeStore, RedisTotpChallengeStore>();
        services.AddSingleton<IStepUpTokenStore, RedisStepUpTokenStore>();

        services.AddScoped<IStepUpService, StepUpService>();

        services.AddScoped<ISignInMethodReader, SignInMethodReader>();

        services.AddScoped<IPasswordVerifier, PasswordVerifier>();

        services.AddSingleton<IValidateOptions<WebAuthnOptions>, WebAuthnOptionsValidator>();
        services
            .AddOptions<WebAuthnOptions>()
            .Bind(configuration.GetSection(WebAuthnOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IWebAuthnChallengeStore, RedisWebAuthnChallengeStore>();
        services.AddSingleton<IOidcHandoffStore, RedisOidcHandoffStore>();

        services.AddScoped<IWebAuthnService, WebAuthnService>();
        services.AddScoped<IAuthorizationService, AuthorizationService>();
        services.AddScoped<IHouseholdService, HouseholdService>();
        services.AddScoped<IDeviceAreaLabelService, DeviceAreaLabelService>();
        services.AddScoped<IAdministrationService, AdministrationService>();
        services.AddScoped<IEgressSecurityService, EgressSecurityService>();
        services.AddScoped<AuditWriter>();
        services.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<AuditWriter>());
        services.AddScoped<IAuditWriteConfirmation>(sp => sp.GetRequiredService<AuditWriter>());
        services.AddSingleton<IPluginAuditSink, HostEndpointAuditSink>();
        services.AddHostedService<AuditRetentionHostedService>();

        services.AddSingleton<Reeve.Infrastructure.Security.BlockedEgressRecorder>();
        services.AddSingleton<Reeve.Infrastructure.Security.IBlockedEgressRecorder>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Security.BlockedEgressRecorder>());
        services.AddHostedService<Reeve.Infrastructure.Security.BlockedEgressWriter>();
        services.AddHostedService<Reeve.Infrastructure.Security.BlockedEgressRetentionHostedService>();

        services.AddScoped<IDashboardService, DashboardService>();
        services.AddSingleton<IAnalyticsSourceSelector>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AnalyticsOptions>>().Value;
            return new AnalyticsSourceSelector(TimeSpan.FromDays(options.RoutingThresholdDays));
        });
        services.AddScoped<DeviceTelemetryHourlyQueries>();
        services.AddScoped<IAnalyticsService, AnalyticsService>();
        services.AddScoped<IIntegrationService, IntegrationService>();
        services.AddScoped<Reeve.Application.Integrations.IMatterBridgeIntegrationService, MatterBridgeIntegrationService>();
        services.AddScoped<IDeviceExposureMetadataStore, SqlDeviceExposureMetadataStore>();
        services.AddScoped<IGeofenceService, GeofenceService>();
        services.AddBabyMonitor(configuration);
        services.AddScoped<ILocationService, LocationService>();
        services.AddScoped<IUserPresenceDeviceRemoval, Reeve.Infrastructure.Locations.UserPresenceDeviceRemoval>();
        services.AddScoped<IUserPreferencesService, UserPreferencesService>();
        services.AddScoped<IOnboardingService, OnboardingService>();
        services.AddScoped<Reeve.Application.Onboarding.IOnboardingSessionStore, Reeve.Infrastructure.Onboarding.OnboardingSessionStore>();
        services.AddScoped<Reeve.Application.Onboarding.IOnboardingCorrelationService, Reeve.Infrastructure.Onboarding.OnboardingCorrelationService>();
        services.AddScoped<Reeve.Application.Onboarding.IDeviceOnboardingService, Reeve.Infrastructure.Onboarding.DeviceOnboardingService>();
        services.AddReeveJob<Reeve.Infrastructure.Onboarding.OnboardingSessionMaintenanceJob>(Reeve.Infrastructure.Onboarding.OnboardingSessionMaintenanceJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddScoped<IPushDeviceService, PushDeviceService>();
        services.AddScoped<IConsumptionCalculationService, ConsumptionCalculationService>();
        services.AddSingleton<IFormulaEngine, FormulaEngine>();
        services.AddSingleton<IScheduledCoefficientResolver, ScheduledCoefficientResolver>();
        services.AddScoped<ITariffEvaluationService, TariffEvaluationService>();
        services.AddScoped<IUtilityMeterService, UtilityMeterService>();
        services.AddScoped<IMeterSourceWriteGuard>(sp => new PluginDeletionMeterSourceGuard(
            sp.GetRequiredService<ReeveDbContext>(),
            new Lazy<Reeve.Cluster.IClusterSlots>(() => sp.GetRequiredService<Reeve.Cluster.IClusterSlots>())));
        services.AddSingleton<DeltaUsageMeterIndex>();
        services.AddScoped<ITariffService, TariffService>();
        services.AddScoped<UtilityDeviceAccessFilter>();
        services.AddScoped<IUtilityAggregationService, UtilityAggregationService>();
        services.AddScoped<IUtilityPreviewService, UtilityPreviewService>();
        services.AddScoped<DeviceService>();
        services.AddScoped<IDeviceModelFindingStore, EfDeviceModelFindingStore>();
        services.AddScoped<IDeviceModelFindingQuery, EfDeviceModelFindingQuery>();
        services.AddScoped<IDeviceModelFindingVisibility, DeviceModelFindingVisibility>();
        services.AddScoped<IDeviceModelEventQuery, EfDeviceModelEventQuery>();
        services.AddScoped<IDeviceReferenceSource, AutomationTriggerReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, AutomationInputReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, SceneActionReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, WorkflowReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, ChannelLabelReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, Reeve.Infrastructure.BabyMonitor.BabyMonitorProfileReferenceSource>();
        services.AddScoped<IDeviceReferenceSource, Reeve.Infrastructure.Utility.UtilityMeterReferenceSource>();
        services.AddScoped<IDeviceModelRevalidator, DeviceModelRevalidator>();
        services.AddScoped<IDeviceModelAlerts, DeviceModelAlerts>();
        services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelOptions>, Reeve.Infrastructure.Devices.ModelChanges.DeviceModelOptionsValidator>();
        services.AddOptions<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelOptions>()
            .Bind(configuration.GetSection("DeviceModel")).ValidateOnStart();
        services.AddDeviceModelGate();
        services.AddScoped<Reeve.Infrastructure.Devices.ModelChanges.IDeviceModelRedescribeSourceResolver,
            Reeve.Infrastructure.Devices.ModelChanges.DeviceModelRedescribeSourceResolver>();
        services.AddScoped<Reeve.Infrastructure.Devices.ModelChanges.RedescribeJobHandler>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceRediscoveryService,
            Reeve.Infrastructure.Devices.ModelChanges.DeviceRediscoveryService>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceModelCollapseHandler,
            Reeve.Infrastructure.Devices.ModelChanges.CollapseJobHandler>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory, Reeve.Infrastructure.Plugins.Repairs.PluginIssueRegistryFactory>();
        services.AddScoped<Reeve.Infrastructure.Devices.ModelChanges.ICollapseStuckFacts, Reeve.Infrastructure.Devices.ModelChanges.EfCollapseStuckFacts>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.ICollapseStuckAlerts, Reeve.Infrastructure.Devices.ModelChanges.CollapseStuckAlerts>();
        services.AddScoped<Reeve.Infrastructure.Devices.MissingReferences.MissingReferenceAlerts>();
        services.AddScoped<Reeve.Infrastructure.Devices.MissingReferences.IDeviceKeptForMetersFacts,
            Reeve.Infrastructure.Devices.MissingReferences.EfDeviceKeptForMetersFacts>();
        services.AddScoped<Reeve.Infrastructure.Devices.MissingReferences.IDeviceKeptForMetersAlerts,
            Reeve.Infrastructure.Devices.MissingReferences.DeviceKeptForMetersAlerts>();
        services.AddScoped<Reeve.Infrastructure.Automations.Triggers.SunTriggerLocationAlert>();
        services.AddScoped<Reeve.Infrastructure.Automations.ScriptPluginAlert>();
        services.AddScoped<Reeve.Infrastructure.Automations.ITriggerArmAlertFacts, Reeve.Infrastructure.Automations.EfTriggerArmAlertFacts>();
        services.AddScoped<Reeve.Infrastructure.Automations.TriggerArmAlerts>();
        services.AddScoped<Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceAutomations>();
        services.AddSingleton<Reeve.Infrastructure.Devices.MissingReferences.IRemovedDeviceRunCheck,
            Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceRunCheck>();
        services.AddSingleton<Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceSignal>();
        services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(sp =>
            new Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceCapture(
                sp.GetRequiredService<Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceSignal>()));
        services.AddHostedService<Reeve.Infrastructure.Devices.MissingReferences.RemovedDeviceStopWorker>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceModelRedescribeHandler,
            Reeve.Infrastructure.Devices.ModelChanges.RedescribeJobHandler>();
        services.AddHostedService<Reeve.Infrastructure.Devices.ModelChanges.RedescribeRelayHandler>();
        services.AddHostedService<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelJobWorker>();
        services.AddReeveJob<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelRetentionJob>(Reeve.Infrastructure.Devices.ModelChanges.DeviceModelRetentionJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddScoped<Reeve.Infrastructure.Devices.ModelChanges.RetiredDevicePurger>();
        services.TryAddScoped<IDeviceModelFindingDeltaNotifier, NoOpDeviceModelFindingDeltaNotifier>();
        services.AddScoped<IDeviceService>(serviceProvider => serviceProvider.GetRequiredService<DeviceService>());
        services.AddScoped<Reeve.PluginAbstractions.Devices.IDeviceService>(serviceProvider => serviceProvider.GetRequiredService<DeviceService>());
        services.AddScoped<Reeve.Infrastructure.Cameras.ICameraMediaAccess, Reeve.Infrastructure.Cameras.CameraMediaAccess>();
        services.AddScoped<Reeve.Infrastructure.Cameras.CameraMediaOriginResolver>();
        services.AddScoped<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraPaths>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraCodecs>();
        services.AddScoped<Reeve.Infrastructure.Cameras.ICameraTransportObstacles,
            Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneTransportObstacles>();
        services.AddScoped<Reeve.Infrastructure.Cameras.ICameraMediaOriginResolver>(sp =>
            new Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraMediaOriginResolver(
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.CameraMediaOriginResolver>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraPaths>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.Go2RtcRemuxClient>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraCodecs>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneSettings>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneSwitches>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraMediaOriginResolver>>()));
        services.AddScoped<Reeve.Infrastructure.Cameras.CameraWebRtcSessionOpener>();
        services.AddScoped<Reeve.Infrastructure.Cameras.ICameraWebRtcSessionOpener>(sp =>
            new Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneWebRtcSessionOpener(
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.CameraWebRtcSessionOpener>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCameraPaths>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneWhepClient>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestSessions>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneSwitches>(),
                sp.GetRequiredService<Reeve.Application.Cameras.MediaPlane.IViewerNegotiationRecorder>(),
                sp.GetRequiredService<ISystemClock>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneWebRtcSessionOpener>>()));
        Reeve.Infrastructure.Cameras.CameraProxyClientRegistration.AddCameraProxyClient(services);
        Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneRegistration.AddMediaPlaneClients(services);
        services.AddScoped<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlanePathSweep,
            Reeve.Infrastructure.Cameras.MediaPlane.MediaPlanePathReconciler>();
        services.AddReeveJob<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlanePathSweepJob>(Reeve.Infrastructure.Cameras.MediaPlane.MediaPlanePathSweepJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services.AddScoped<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestNegotiator>(sp =>
            new Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestNegotiator(
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.CameraWebRtcSessionOpener>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneSettings>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestNegotiator>>()));

        services.AddSingleton(sp =>
            new Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestSessions(
                sp.GetRequiredService<IOptions<CameraMediaPlaneOptions>>().Value.IngestCapacity,
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneIngestSessions>>()));
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneHardwareProbeCache>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneCredentials, Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneCredentials>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneLocation>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.IMediaPlaneSettings>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneLocation>());
        services.AddHostedService<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneLocationRefresher>();
        services.AddSingleton<Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneSwitches>();
        services.AddScoped<Reeve.Application.Cameras.IMediaPlaneAdministrationService,
            Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneAdministrationService>();
        services.AddSingleton<
            Reeve.Infrastructure.Integrations.MatterBridge.IMatterBridgeMediaTicketService,
            Reeve.Infrastructure.Integrations.MatterBridge.MatterBridgeMediaTicketService>();
        services
            .AddOptions<CameraMediaOptions>()
            .Bind(configuration.GetSection(CameraMediaOptions.SectionName));

        services
            .AddOptions<CameraMediaPlaneOptions>()
            .Bind(configuration.GetSection(CameraMediaPlaneOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<CameraMediaPlaneOptions>, CameraMediaPlaneOptionsValidator>();
        services.AddSingleton<Reeve.Application.Cameras.MediaPlane.IViewerIceServers,
            Reeve.Infrastructure.Cameras.MediaPlane.MediaPlaneViewerIceServers>();
        services.AddSingleton<Reeve.Application.Telemetry.MediaPlaneMetrics>();
        services.AddSingleton<Reeve.Application.Cameras.MediaPlane.IViewerNegotiationRecorder,
            Reeve.Infrastructure.Cameras.MediaPlane.ViewerNegotiationRecorder>();
        services.AddScoped<Reeve.Application.Cameras.MediaPlane.IViewerNegotiationStore,
            Reeve.Infrastructure.Cameras.MediaPlane.ViewerNegotiationStore>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.RedisTelemetryLastValueStore>(sp =>
            new Reeve.Infrastructure.Plugins.RedisTelemetryLastValueStore(
                new Lazy<StackExchange.Redis.IConnectionMultiplexer>(
                    () => sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()),
                sp.GetRequiredService<ISystemClock>(),
                sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.RedisTelemetryLastValueStore>>(),
                sp.GetService<Reeve.Application.Telemetry.DomainMetrics>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.ITelemetryLastValueStore>(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.RedisTelemetryLastValueStore>());
        services.AddSingleton<Reeve.Infrastructure.Cameras.ICameraViewerSlotGate, Reeve.Infrastructure.Cameras.ClusterCameraViewerSlotGate>();
        services.AddScoped<IPrivilegedDeviceCommandDispatcher>(serviceProvider => serviceProvider.GetRequiredService<DeviceService>());
        services.AddScoped<ICommandAssignmentPreflight>(serviceProvider => serviceProvider.GetRequiredService<DeviceService>());
        services.AddScoped<ISourceTargetedCommandDispatcher>(serviceProvider => serviceProvider.GetRequiredService<DeviceService>());
        services.AddScoped<IPhysicalDeviceService, PhysicalDeviceService>();
        services.AddScoped<IDeviceEventLogQueryService, DeviceEventLogQueryService>();
        services.AddSingleton<Reeve.Infrastructure.Devices.Reconciling.InstalledDeviceState>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.DeviceIngestViewPending>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.DeviceIngestViewCache>();
        services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(sp =>
            new Reeve.Infrastructure.Plugins.DeviceIngestViewInvalidationInterceptor(
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.DeviceIngestViewPending>(),
                () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.DeviceIngestViewCache>()));
        services.AddScoped<ILogicalDeviceService, LogicalDeviceService>();
        services.AddSingleton<IInstanceSourceReader, EfInstanceSourceReader>();
        services.AddSingleton<ISourceRemovalNotifier>(sp => new SourceRemovalNotifier(
            sp.GetRequiredService<IPluginInstanceManager>(), sp.GetRequiredService<IInstanceSourceReader>(),
            sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(), TimeProvider.System,
            sp.GetRequiredService<ILogger<SourceRemovalNotifier>>()));
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddScoped<IPluginInstanceOutage, PluginInstanceOutage>();
        services.AddReeveJob<CommandCleanupJob>(CommandCleanupJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddSingleton<IDeviceHistorySweepSignal>(sp => new DeviceHistorySweepSignal(TimeProvider.System, sp.GetRequiredService<IClusterBus>()));
        services.AddScoped<IDeviceHistoryStore, DeviceHistoryStore>();
        services.AddReeveJob<DeviceHistoryOrphanSweepJob>(DeviceHistoryOrphanSweepJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);
        services.AddSingleton<PluginInstanceCacheJanitor>();
        services.AddScoped<IPluginInstanceLifecycleWriter, PluginInstanceLifecycleWriter>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Flows.InProcessPluginFlows>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Flows.PooledPluginFlows>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Flows.IPluginFlows, Reeve.Infrastructure.Plugins.Flows.PluginFlows>();
        services.AddScoped<PluginManagementService>();
        services.AddScoped<IPluginManagementService>(sp => sp.GetRequiredService<PluginManagementService>());
        services.AddScoped<IActivePluginUpdates, ActivePluginUpdates>();
        services.AddReeveJob<PluginGrantRestoreJob>(PluginGrantRestoreJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddReeveJob<TrustedKeysRevalidationJob>(TrustedKeysRevalidationJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddScoped<PluginDiagnosticsService>();
        services.AddScoped<PluginViewService>();

        services
            .AddOptions<ConfigFlowOptions>()
            .Bind(configuration.GetSection(ConfigFlowOptions.SectionName));
        services.AddSingleton<IConfigFlowStore, RedisConfigFlowStore>();
        services.AddScoped<IConfigFlowOrchestrator, ConfigFlowOrchestrator>();
        services.AddScoped<Reeve.Application.Abstractions.IFlowStartPlacement>(sp => new Reeve.Infrastructure.Plugins.Flows.FlowStartPlacementService(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolHostRule>(),
            sp.GetRequiredService<Reeve.Cluster.IClusterGenerations>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.IPluginInstanceManager>(),
            sp.GetRequiredService<Reeve.Application.Alerts.IAlertLookup>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.ConfigFlow.ConfigFlowEndHookRunner>();
        services.AddSingleton<IConfigFlowEndNotifier>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.ConfigFlow.ConfigFlowEndHookRunner>());
        services.AddReeveJob<ConfigFlowReconciliationJob>(ConfigFlowReconciliationJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);

        services.AddSingleton<IRepairFlowSessionStore, Reeve.Infrastructure.Plugins.Repairs.RedisRepairFlowSessionStore>();

        services.AddSingleton<IRepairFlowOrchestrator, Reeve.Infrastructure.Plugins.Repairs.RepairFlowOrchestrator>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Repairs.IRepairFlowHostServicesFactory, Reeve.Infrastructure.Plugins.Repairs.RepairFlowHostServicesFactory>();

        services.AddSingleton<Reeve.Infrastructure.Plugins.Repairs.SystemAlertBus>();
        services.AddSingleton<Reeve.PluginAbstractions.Alerts.ISystemAlertBus>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.SystemAlertBus>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.IAlertSubscriberGrants>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.SystemAlertBus>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberSlots>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.SystemAlertBus>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberWithdrawal>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.SystemAlertBus>());

        services
            .AddOptions<PluginOAuthOptions>()
            .Bind(configuration.GetSection(PluginOAuthOptions.SectionName));
        services.AddScoped<OAuthStepHandler>();
        services.AddSingleton<PluginOAuthClientTokenStore>();
        services.AddSingleton<IPluginOAuthClientTokenStore>(sp => sp.GetRequiredService<PluginOAuthClientTokenStore>());
        services.AddSingleton<IPluginOAuthEgress, PluginOAuthEgress>();
        services.AddHttpClient(Reeve.Infrastructure.Plugins.OAuth.OAuthClientTokenRefreshRunner.RefreshClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(10);
        })
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, tlsSubsystem: "core:oauth-refresh");
            })
            .AddEgressAttribution("core:oauth-refresh");
        services.AddSingleton<Reeve.Infrastructure.Plugins.OAuth.OAuthReauthAlert>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.OAuth.IRemoteOAuthRefreshContexts>(sp =>
            ActivatorUtilities.CreateInstance<Reeve.Infrastructure.Plugins.OAuth.RemoteOAuthRefreshContexts>(
                sp, new Lazy<IPluginInstanceManager>(() => sp.GetRequiredService<IPluginInstanceManager>())));
        services.AddSingleton<Reeve.Infrastructure.Plugins.OAuth.OAuthClientTokenRefreshRunner>();
        services.AddReeveTenureUnit<Reeve.Infrastructure.Cluster.OwnedUnits.OAuthTokenRefreshOwnedUnit>(
            Reeve.Infrastructure.Cluster.OwnedUnits.OAuthTokenRefreshOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.TryAddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
        services.TryAddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();

        services.AddSingleton<Automations.IWorkflowScriptingStartGate, Automations.WorkflowScriptingStartGate>();
        services.AddSingleton<Automations.IRetiringBlocksStartGate, Automations.RetiringBlocksStartGate>();
        services.AddSingleton<IScriptHostServicesFactory, ScriptHostServicesFactory>();
        services.AddSingleton<IWebhookTriggerService, WebhookTriggerService>();
        services.AddSingleton<Reeve.Infrastructure.Automations.IWorkflowDebugStarts, Reeve.Infrastructure.Automations.WorkflowDebugStarts>();
        services.AddScoped<IWebhookManagementService, WebhookManagementService>();
        services.AddWorkflowBlockRegistry();
        services.AddSingleton<TriggerPluginRegistry>(sp =>
        {
            var diRegistrations = sp.GetServices<ITriggerPluginRegistration>();
            var factories = sp.GetServices<ITriggerPluginFactory>();
            return new TriggerPluginRegistry(factories, diRegistrations);
        });
        services.AddSingleton(sp => new TriggerConfigProtector(
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            () => sp.GetRequiredService<TriggerPluginRegistry>(),
            sp.GetRequiredService<ILogger<TriggerConfigProtector>>(),
            sp.GetRequiredService<IKnownSecretRegistry>()));
        services.AddScoped<WorkflowService>();
        services.AddScoped<IWorkflowService>(sp => sp.GetRequiredService<WorkflowService>());
        services.AddScoped<Reeve.PluginAbstractions.Automations.IWorkflowService>(sp => sp.GetRequiredService<WorkflowService>());
        services.AddScoped<IWorkflowBundleService, WorkflowBundleService>();
        services.AddScoped<WorkflowDraftPublisher>();
        services.AddScoped<IAutomationFolderService, AutomationFolderService>();
        services.AddScoped<Reeve.Application.Scenes.ISceneService, SceneService>();
        services.AddScoped<Reeve.PluginAbstractions.Automations.ISceneService>(sp => sp.GetRequiredService<Reeve.Application.Scenes.ISceneService>() as SceneService ?? throw new InvalidOperationException("SceneService not registered."));
        services.AddScoped<IAutomationService, AutomationService>();
        services.AddScoped<Reeve.Application.Automations.IPropertyTargetDeviceTypes, Automations.PropertyTargetDeviceTypes>();
        services.AddSingleton(sp => new Cluster.WindowClaim(
            sp.GetRequiredService<Reeve.Cluster.Redis.IRedisClaims>(),
            sp.GetRequiredService<Reeve.Application.Telemetry.DomainMetrics>(),
            sp.GetRequiredService<ILogger<Cluster.WindowClaim>>()));
        services.AddSingleton(sp => new Cluster.HolderWindowClaim(
            new Lazy<StackExchange.Redis.IConnectionMultiplexer>(
                () => sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>()),
            sp.GetRequiredService<Reeve.Application.Telemetry.DomainMetrics>(),
            sp.GetRequiredService<ILogger<Cluster.HolderWindowClaim>>()));
        services.AddSingleton<Reeve.Application.Abstractions.ICooldownGate>(sp =>
            new Reeve.Infrastructure.Automations.Triggers.ClusterCooldownGate(sp.GetRequiredService<Cluster.WindowClaim>()));
        services.AddSingleton(sp => new Lazy<Reeve.Application.Abstractions.ICooldownGate>(
            () => sp.GetRequiredService<Reeve.Application.Abstractions.ICooldownGate>()));
        services.AddSingleton(sp => (ReeveWorkflow.Core.Execution.WorkflowEngine)sp.GetRequiredService<IWorkflowEngine>());
        services.AddSingleton<Automations.IWorkflowDeleteAudit>(sp => new Automations.WorkflowDeleteAudit(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<ILogger<Automations.WorkflowDeleteAudit>>()));
        services.AddSingleton<IWorkflowCoordinators>(sp =>
            new EngineWorkflowCoordinators(sp.GetRequiredService<ReeveWorkflow.Core.Execution.WorkflowEngine>()));
        services.AddSingleton<WorkflowDeletionConvergence>();
        services.AddSingleton<AutomationTriggerReloader>();
        services.AddSingleton<IAutomationTriggerReloader>(sp => sp.GetRequiredService<AutomationTriggerReloader>());
        services.AddSingleton<Automations.Triggers.ITriggerStateCondition, Automations.Triggers.StateChangeStateCondition>();
        services.AddSingleton<Automations.Triggers.TriggerStateConditionRegistry>();
        services.AddSingleton<Automations.IWorkflowOwnerDeviceView, Automations.WorkflowOwnerDeviceView>();
        services.AddSingleton<Automations.AutomationTriggerMatchGate>();
        services.AddKeyedSingleton<TimeProvider>("trigger-start", TimeProvider.System);
        services.AddSingleton<Reeve.Infrastructure.Automations.ITriggerSyncSource, Reeve.Infrastructure.Automations.GenerationTriggerSyncSource>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Automations.TriggerLanes(
            sp.GetRequiredService<IOwnershipCoordinationMode>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolHostRule>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolAssignments>(),
            triggerTypeId => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar>()
                .DeclaredTriggerOwnerOf(triggerTypeId)));
        services.AddSingleton<Reeve.Infrastructure.Automations.Placement.IWorkflowRunPlacement>(sp =>
            new Reeve.Infrastructure.Automations.Placement.WorkflowRunPlacementService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<Reeve.Infrastructure.Cluster.IOwnershipCoordinationMode>(),
                blockTypeId => sp.GetRequiredService<WorkflowBlockRegistry>().OwnerOf(blockTypeId),
                sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolHostRule>(),
                poolId => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PoolCalls>().PublishesPool(poolId)));
        services.AddSingleton<Reeve.Infrastructure.Automations.Placement.FireStartForwarding>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Automations.Placement.ForwardedFireStartHost(
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.ReplicaEligibility>(),
            sp.GetRequiredService<Reeve.Infrastructure.Automations.Placement.IWorkflowRunPlacement>(),
            sp.GetRequiredService<Reeve.Infrastructure.Automations.TriggerSyncRunner>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Automations.Placement.ForwardedFireStartHost>>()));
        services.AddHostedService<Reeve.Infrastructure.Automations.Placement.ForwardedFireStartRelayHandler>();
        services.AddSingleton<Reeve.Infrastructure.Automations.TriggerSyncRunner>();
        services.AddReeveUnit<Reeve.Infrastructure.Cluster.OwnedUnits.TriggerHostOwnedUnit>(
            Reeve.Infrastructure.Cluster.OwnedUnits.TriggerHostOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddHostedService<Reeve.Infrastructure.Automations.FeedDrivenTriggerHostedService>();

        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>();
        services.AddSingleton<Reeve.Application.Workflows.IWorkflowExecutionStateStore>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>());

        services.AddSingleton<Reeve.Application.Workflows.IStrandedJournalEntryStore,
            Reeve.Infrastructure.Workflows.StrandedJournalEntryStore>();
        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowJournalReconciler>();
        services.AddSingleton<Reeve.Infrastructure.Workflows.WorkflowRunCanceller>();
        services.AddReeveUnit<Reeve.Infrastructure.Cluster.OwnedUnits.WorkflowJournalReconcileOwnedUnit>(
            Reeve.Infrastructure.Cluster.OwnedUnits.WorkflowJournalReconcileOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services
            .AddOptions<HostingOptions>()
            .Bind(configuration.GetSection(HostingOptions.SectionName))
            .Validate(options => options.IsInRange, HostingOptions.RangeMessage)
            .Validate(options => options.IsStartupInRange, HostingOptions.StartupRangeMessage);
        services.AddOptions<HostOptions>().Configure<IOptions<HostingOptions>>(
            (target, source) =>
            {
                target.ShutdownTimeout = TimeSpan.FromSeconds(source.Value.ShutdownTimeoutSeconds);
                target.StartupTimeout = TimeSpan.FromSeconds(source.Value.StartupTimeoutSeconds);
                target.ServicesStartConcurrently = false;
            });

        services
            .AddOptions<DebugOptions>()
            .Bind(configuration.GetSection(DebugOptions.SectionName))
            .ValidateAnnotations<DebugOptions, DebugOptionsAnnotationsValidator>(DebugOptions.SectionName)
            .ValidateOnStart();
        services.AddOptions<ReeveWorkflow.Debug.WorkflowDebugOptions>().Configure<IOptions<DebugOptions>>(
            (target, source) =>
            {
                target.SnapshotRetentionDays = source.Value.SnapshotRetentionDays;
                target.OrphanedSessionTimeoutSeconds = source.Value.OrphanedSessionTimeoutSeconds;
            });

        services.AddSingleton<Automations.Seams.ReeveWorkflowClock>();

        services.AddSingleton<TimeProvider>(sp => sp.GetRequiredService<Automations.Seams.ReeveWorkflowClock>());

        ReeveWorkflow.Debug.WorkflowDebugServiceCollectionExtensions.AddWorkflowDebug(
            services,
            clock: sp => sp.GetRequiredService<Automations.Seams.ReeveWorkflowClock>(),
            seams: debug =>
            {
                debug.Notifier.Use<Automations.Seams.ReeveWorkflowDebugNotifier>();
                debug.BlobStore.Use<Automations.Seams.ReeveWorkflowDebugBlobStore>();
            });

        services.TryAddSingleton<Reeve.Application.Automations.IWorkflowDebugNotifier,
            Reeve.Infrastructure.Automations.NullWorkflowDebugNotifier>();
        ReeveWorkflow.History.WorkflowHistoryServiceCollectionExtensions.AddWorkflowRetention(services, options =>
        {
            var configured = ReadWorkflowOptions(configuration);
            options.Versions = new ReeveWorkflow.History.WorkflowVersionRetentionOptions
            {
                MaxVersionsPerWorkflow = configured.Retention.MaxVersionsPerWorkflow,
                RetentionDays = configured.Retention.RetentionDays,
            };
            options.ExecutionHistory = new ReeveWorkflow.History.WorkflowExecutionHistoryRetentionOptions
            {
                RetentionDays = configured.ExecutionHistory.RetentionDays,
                DeleteBatchSize = configured.ExecutionHistory.DeleteBatchSize,
                MaxDeletesPerSweep = configured.ExecutionHistory.MaxDeletesPerSweep,
                SweepIntervalHours = configured.ExecutionHistory.SweepIntervalHours,
                MaxSweepSeconds = configured.ExecutionHistory.MaxSweepSeconds,
            };
        }, sp => sp.GetRequiredService<Automations.Seams.ReeveWorkflowClock>());

        services.AddSingleton<Reeve.Application.Automations.IWorkflowSuspensionService,
            Reeve.Infrastructure.Automations.WorkflowSuspensionService>();
        services.AddSingleton<Automations.Seams.ReeveWorkflowWakeSource>();
        services.AddHostedService<Automations.Seams.ReeveWorkflowPredicateWakeFeed>();
        services.TryAddSingleton<Reeve.Application.Bootstrap.ISafeModeState>(
            new Reeve.Application.Bootstrap.SafeModeState(false, null));

        services
            .AddOptions<ApplicationOptions>()
            .Bind(configuration.GetSection(ApplicationOptions.SectionName));

        services
            .AddOptions<BlueprintsOptions>()
            .Bind(configuration.GetSection(BlueprintsOptions.SectionName));
        services
            .AddOptions<BlueprintMarketplaceOptions>()
            .Bind(configuration.GetSection(BlueprintMarketplaceOptions.SectionName));
        services.TryAddTransient<Reeve.Egress.SafeRedirectHandler>();
        services.AddHttpClient("blueprints")
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, allowAutoRedirect: false, tlsSubsystem: "core:blueprints");
            })
            .AddEgressAttribution("core:blueprints")
            .AddHttpMessageHandler<Reeve.Egress.SafeRedirectHandler>()
            .ConfigureHttpClient((sp, client) =>
            {
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                client.Timeout = opts.RequestTimeout;
            });
        services.AddHttpClient("resource-index")
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, allowAutoRedirect: false, tlsSubsystem: "core:resource-index");
            })
            .AddEgressAttribution("core:resource-index")
            .AddHttpMessageHandler<Reeve.Egress.SafeRedirectHandler>()
            .ConfigureHttpClient((sp, client) =>
            {
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                client.Timeout = opts.RequestTimeout;
            });
        services.AddScoped<Reeve.Application.Blueprints.IBlueprintEntityResolver, BlueprintEntityResolver>();
        services.AddScoped<Reeve.Application.Blueprints.BlueprintBindingValidator>();
        services.AddScoped<BlueprintRepositoryService>();
        services.AddScoped<IBlueprintRepositoryService>(sp => sp.GetRequiredService<BlueprintRepositoryService>());
        services.AddScoped<IBlueprintMarketplaceService, BlueprintMarketplaceService>();
        services.AddSingleton<Reeve.Infrastructure.Blueprints.BlueprintRepositorySyncRunner>();
        services.AddReeveUnit<Reeve.Infrastructure.Cluster.OwnedUnits.BlueprintRepositorySyncOwnedUnit>(
            Reeve.Infrastructure.Cluster.OwnedUnits.BlueprintRepositorySyncOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddReeveJob<BlueprintValidationJob>(BlueprintValidationJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services
            .AddOptions<WidgetsOptions>()
            .Bind(configuration.GetSection(WidgetsOptions.SectionName));
        services
            .AddOptions<WidgetGalleryOptions>()
            .Bind(configuration.GetSection(WidgetGalleryOptions.SectionName))
            .ValidateAnnotations<WidgetGalleryOptions, WidgetGalleryOptionsAnnotationsValidator>(WidgetGalleryOptions.SectionName);
        services.AddHttpClient("widgets")
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, allowAutoRedirect: false, tlsSubsystem: "core:widgets");
            })
            .AddEgressAttribution("core:widgets")
            .AddHttpMessageHandler<Reeve.Egress.SafeRedirectHandler>()
            .ConfigureHttpClient((sp, client) =>
            {
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                client.Timeout = opts.RequestTimeout;
            });
        services.AddScoped<WidgetRepositoryService>();
        services.AddScoped<IWidgetRepositoryService>(sp => sp.GetRequiredService<WidgetRepositoryService>());
        services.AddSingleton<Reeve.Infrastructure.Widgets.WidgetRepositorySyncRunner>();
        services.AddReeveUnit<Reeve.Infrastructure.Cluster.OwnedUnits.WidgetRepositorySyncOwnedUnit>(
            Reeve.Infrastructure.Cluster.OwnedUnits.WidgetRepositorySyncOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddScoped<IWidgetGalleryService, WidgetGalleryService>();
        services.AddSingleton<IWidgetPreviewSessionService, Reeve.Infrastructure.Widgets.RedisWidgetPreviewSessionService>();

        services.AddPluginsOptions(configuration);
        services
            .AddOptions<PluginDiagnosticsViewOptions>()
            .Bind(configuration.GetSection(PluginDiagnosticsViewOptions.SectionName));

        services.AddTransient<GitHubAllowlistHandler>();
        services.AddTransient<GitHubAuthHandler>();
        services.AddTransient<GitHubRetryHandler>();
        services.AddHttpClient("github", client =>
        {
            client.BaseAddress = new Uri("https://api.github.com/");
            client.Timeout = TimeSpan.FromMinutes(2);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(Reeve.Infrastructure.Versioning.HostUserAgent.Value);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        })
        .AddHttpMessageHandler<GitHubAuthHandler>()
        .AddHttpMessageHandler<GitHubRetryHandler>()
        .AddHttpMessageHandler<GitHubAllowlistHandler>();

        services.AddSingleton<Reeve.Infrastructure.Plugins.Providers.GitHubPluginProvider>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Providers.GitLabPluginProvider>();

        services.AddSingleton<Reeve.Infrastructure.Plugins.IEnabledPluginInstanceIds,
            Reeve.Infrastructure.Plugins.EfEnabledPluginInstanceIds>();
        services.AddScoped<Reeve.Infrastructure.Plugins.PluginSensitiveConfigMigrator>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginInstallActivator>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginSensitiveConfigMigrationRunner>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstallActivator>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.RejectedOciTagMemo>();
        services.AddScoped<PluginRepositoryService>();
        services.AddScoped<Reeve.Application.Plugins.IPluginRepositoryService>(sp => sp.GetRequiredService<PluginRepositoryService>());
        services.AddScoped<Reeve.Infrastructure.Plugins.IInstalledSignatureRevalidator>(sp => sp.GetRequiredService<PluginRepositoryService>());
        services.AddScoped<Reeve.Infrastructure.Plugins.IPluginInstalledArtifactDeleter>(
            sp => sp.GetRequiredService<PluginRepositoryService>());

        services.AddClusterBus();

        services.AddSingleton<Reeve.Infrastructure.Plugins.InstalledPluginManifestCache>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.WorkloadManifestParseMemo>();

        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginArtifactRePull>(
            sp => new Reeve.Infrastructure.Plugins.ScopedArtifactRePull(sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginInstallActivator>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstallActivator>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginUninstallTombstoneReader,
            Reeve.Infrastructure.Plugins.EfPluginUninstallTombstoneReader>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginInstallGate,
            Reeve.Infrastructure.Plugins.PluginInstallInFlight>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginTypeActivationGate>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginDirectoriesInUse>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginVersionPruner,
            Reeve.Infrastructure.Plugins.PluginVersionPruner>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginArtifactRetention,
            Reeve.Infrastructure.Plugins.PluginArtifactRetention>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginInstallBroadcaster>(sp =>
            new Reeve.Infrastructure.Plugins.PluginInstallBroadcaster(
                replicaIdentity: sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
                lockProvider: sp.GetRequiredService<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
                activator: sp.GetRequiredService<Reeve.Infrastructure.Plugins.IPluginInstallActivator>(),
                logger: sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.PluginInstallBroadcaster>>(),
                artifactDeleter: new Reeve.Infrastructure.Plugins.ScopedArtifactDeleter(sp.GetRequiredService<IServiceScopeFactory>()),
                scopeFactory: sp.GetRequiredService<IServiceScopeFactory>(),
                clusterBus: sp.GetRequiredService<Reeve.Application.Abstractions.IClusterBus>(),
                activationGate: sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginTypeActivationGate>(),
                pluginRegistry: sp.GetRequiredService<PluginRegistry>(),
                manifestCache: sp.GetRequiredService<Reeve.Infrastructure.Plugins.InstalledPluginManifestCache>(),
                runtimeRecords: sp.GetRequiredService<Reeve.Infrastructure.Plugins.Runtime.PluginRuntimeRecords>(),
                turnRunner: new Lazy<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRunner>(
                    () => sp.GetRequiredService<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRunner>()),
                pluginsOptions: sp.GetRequiredService<IOptions<Reeve.Infrastructure.Plugins.PluginsOptions>>(),
                installGate: sp.GetRequiredService<Reeve.Infrastructure.Plugins.IPluginInstallGate>(),
                alertSubscribers: sp.GetRequiredService<Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberWithdrawal>(),
                blockRetirements: sp.GetRequiredService<Reeve.Infrastructure.Plugins.NativeBlockRetirements>(),
                pooledTypeRelease: sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeRelease>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginTypeApplier>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstallBroadcaster>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.IPluginTypeUpdateProbe,
            Reeve.Infrastructure.Plugins.Cluster.ScopedPluginTypeUpdateProbe>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Cluster.IPluginTypeCatchUp,
            Reeve.Infrastructure.Plugins.Cluster.PluginTypeCatchUp>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnsInFlight>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnRunner>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollLocalTurnQueue>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollLocalTurnQueue>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollLocalTurnQueue>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginInstallPublisher>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstallBroadcaster>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginInstallApplier>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstallBroadcaster>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.IInstalledPluginTypeResolver,
            Reeve.Infrastructure.Plugins.InstalledPluginTypeResolver>();
        services.AddHostedService<Reeve.Infrastructure.Plugins.PluginInstallBroadcasterLifetime>();
        services.AddHostedService<Reeve.Infrastructure.Workloads.PluginRoll.PluginRollTurnDrain>();

        services.AddScoped<Reeve.Application.Plugins.IPluginMarketplaceService>(sp => sp.GetRequiredService<PluginMarketplaceService>());
        services.AddScoped<PluginMarketplaceService>();
        services.AddScoped<Reeve.Application.Plugins.IPluginPermissionsService, Reeve.Infrastructure.Plugins.PluginPermissionsService>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolPlacements, Reeve.Infrastructure.Plugins.Pools.PoolPlacements>();
        services.AddSingleton<Func<Reeve.Application.ReplicaStatus.IPoolHostTable>>(
            sp => sp.GetRequiredService<Reeve.Application.ReplicaStatus.IPoolHostTable>);
        services.AddSingleton<Func<Reeve.Infrastructure.Plugins.Pools.IPoolHostRefusals>>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolHostRefusals>);
        services.AddSingleton<Func<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IRemotePlugins>>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IRemotePlugins>);
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.IPoolAssignmentForward>(sp => new Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolAssignmentForward(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolHostRule>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Cluster.PoolForward.IPoolTypeForward>));
        services.AddSingleton<Func<Reeve.Infrastructure.Plugins.Pools.IPoolAssignmentForward>>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.IPoolAssignmentForward>);
        services.AddScoped<Reeve.Infrastructure.Plugins.Pools.PluginPoolService>();
        services.AddScoped<Reeve.Application.Plugins.IPluginPoolService>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PluginPoolService>());
        services.AddReeveJob<PluginRepositorySyncJob>(PluginRepositorySyncJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
    }

    public static IReadOnlyDictionary<string, string> ResolveStartupSecretReferencesAsync(
        IConfiguration configuration, IReadOnlyDictionary<string, string> references,
        CancellationToken cancellationToken = default)
        => ResolveStartupSecretReferencesAsync(configuration, references, configureServices: null, cancellationToken);

    internal static IReadOnlyDictionary<string, string> ResolveStartupSecretReferencesAsync(
        IConfiguration configuration, IReadOnlyDictionary<string, string> references,
        Action<IServiceCollection>? configureServices, CancellationToken cancellationToken = default)
    {
        if (references.Count == 0) return new Dictionary<string, string>();
        using var provider = CreateStartupSecretReferenceServiceProvider(configuration, configureServices);
        var resolver = provider.GetRequiredService<ISecretResolver>();
        var logger = provider.GetRequiredService<ILogger<StartupSecretReferenceResolver>>();
        var timeoutSeconds = int.TryParse(Environment.GetEnvironmentVariable("REEVE_SECRET_REF_TIMEOUT_SECONDS"), out var parsed)
            ? Math.Clamp(parsed, 1, 3600) : 240;
        return new StartupSecretReferenceResolver(resolver, logger, TimeProvider.System).ResolveAsync(
            references, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken).GetAwaiter().GetResult();
    }

    internal static ServiceProvider CreateStartupSecretReferenceServiceProvider(
        IConfiguration configuration, Action<IServiceCollection>? configureServices = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddSimpleConsole());
        services.AddHttpClient();
        RegisterSecretProviders(services, configuration);
        var knownSecrets = new KnownSecretRegistry(
            configuration.GetSection("Observability:KnownSecrets").Get<KnownSecretRegistryOptions>() ?? new KnownSecretRegistryOptions());
        services.AddSingleton<IKnownSecretRegistry>(knownSecrets);
        configureServices?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static void RegisterSecretProviders(IServiceCollection services, IConfiguration configuration)
    {
        services.AddHostTlsTrust(configuration);
        services.AddSingleton<SecretDiagnosticsSnapshot>();
        var section = configuration.GetSection("SecretProviders");
        var configured = section.GetChildren().ToArray();
        var providerOptions = new Dictionary<string, VaultProviderOptions>(StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in configured)
        {
            var parameters = provider.GetSection("Parameters");
            SecretProviderConfigurationValidator.RejectReferences(provider.Key, parameters);
            var id = provider["Id"] ?? string.Empty;
            var type = provider["Type"] ?? string.Empty;
            SecretProviderConfigurationValidator.ValidateId(provider.Key, id, seenIds);
            if (!type.Equals("vault", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"SecretProviders entry '{provider.Key}' has unknown type '{type}'.");
            var options = parameters.Get<VaultProviderOptions>() ?? new VaultProviderOptions();
            options = new VaultProviderOptions
            {
                Id = id,
                Type = type,
                Address = options.Address,
                KvMount = options.KvMount,
                Namespace = options.Namespace,
                CaBundle = options.CaBundle,
                AllowedPrefixes = options.AllowedPrefixes,
                Auth = parameters.GetSection("Auth").Get<VaultAuthenticationOptions>() ?? new VaultAuthenticationOptions()
            };
            providerOptions.Add(provider.Key, options);
            if (!Uri.TryCreate(options.Address, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
                throw new InvalidOperationException($"SecretProviders entry '{provider.Key}' requires an absolute HTTP(S) Vault address.");
            if (string.IsNullOrWhiteSpace(options.KvMount))
                throw new InvalidOperationException($"SecretProviders entry '{provider.Key}' requires a KV mount.");
            SecretProviderConfigurationValidator.ValidateAuthentication(provider.Key, options.Auth);

            var name = $"secret-provider:{id}";
            var roots = new System.Security.Cryptography.X509Certificates.X509Certificate2Collection();
            if (!string.IsNullOrWhiteSpace(options.CaBundle))
                roots = VaultCertificateValidation.LoadBundleOrPath(options.CaBundle);
            services.AddHttpClient(name, client => client.Timeout = TimeSpan.FromSeconds(15))
                .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
                {
                    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                    SslOptions = new SslClientAuthenticationOptions
                    {
                        RemoteCertificateValidationCallback = sp.GetRequiredService<CertificateRejectionAlertReporter>()
                            .Wrap(name, sp.GetRequiredService<HostTlsTrust>().WithRoots(roots).ValidationCallback),
                    }.WithoutSessionResumption()
                });
            services.AddSingleton<ISecretProvider>(sp => new VaultSecretProvider(options,
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(name)));
            services.AddHealthChecks().Add(new HealthCheckRegistration($"secret-provider-{id}", sp =>
            {
                var registry = sp.GetRequiredService<ISecretProviderRegistry>();
                if (!registry.TryGet(id, out var registered))
                    throw new InvalidOperationException($"Secret provider '{id}' is missing from the startup registry.");
                return new SecretProviderHealthCheck(registered, sp.GetRequiredService<SecretProviderHealthSnapshot>(),
                    sp.GetRequiredService<TimeProvider>());
            }, HealthStatus.Degraded, ["degraded"]));
        }
        services.AddSingleton<IReadOnlyDictionary<string, VaultProviderOptions>>(providerOptions);
        services.AddSingleton<SecretProviderHealthSnapshot>();
        services.AddHostedService<SecretProviderHealthRefreshHostedService>();
        services.AddSingleton<ISecretProviderRegistry, SecretProviderRegistry>();
        services.AddSingleton<SecretResolver>();
        services.Configure<SecretReferenceOptions>(configuration.GetSection(SecretReferenceOptions.SectionName));
        services.AddSingleton<ISecretResolutionFailureAuditor, SecretResolutionFailureAuditor>();
        services.AddSingleton<CachedSecretResolver>(sp => new CachedSecretResolver(
            sp.GetRequiredService<SecretResolver>(),
            sp.GetRequiredService<IKnownSecretRegistry>(),
            sp.GetRequiredService<ISecretResolutionFailureAuditor>()));
        services.AddSingleton<ISecretResolver>(sp => sp.GetRequiredService<CachedSecretResolver>());
        services.AddSingleton<ISecretRefreshHost, ScopedSecretRefreshHost>();
        services.AddSingleton<SecretReferenceRefreshService>();
        services.AddSingleton<ISecretReferenceRefreshService>(sp => sp.GetRequiredService<SecretReferenceRefreshService>());
        services.AddReeveJob<SecretReferenceRefreshService>(SecretReferenceRefreshService.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
        services.AddHostedService<VaultAuthenticationMaintenanceService>();
        services.AddHostedService<SecretReferenceStartupDiagnosticsService>();
    }

    private static void RegisterWorkflowEngine(IServiceCollection services, IConfiguration configuration, string boundConnectionString)
    {
        var replicaId = Reeve.Infrastructure.Cluster.ReplicaIdResolver.Require(configuration);
        RefuseAReplicaIdNoColumnHolds(replicaId);
        services.AddSingleton<Reeve.Infrastructure.Cluster.IReplicaIdentity>(
            new Reeve.Infrastructure.Cluster.ReplicaIdentity(replicaId));

        services.AddWorkflows(workflows =>
        {
            foreach (var expressionNamespace in Automations.ReeveExpressionNamespaces.All)
                workflows.Defaults.ExpressionNamespaces.Add(expressionNamespace);
            workflows.Defaults.IsMultiReplica = true;
            workflows.Defaults.ReplicaId = replicaId;
            workflows.Defaults.SignalChannels.RestartCancel = Reeve.Application.Abstractions.ClusterChannels.WorkflowRestartCancel;
            workflows.Defaults.SignalChannels.DebugCommands = Reeve.Application.Abstractions.ClusterChannels.WorkflowDebugCommands;
            workflows.Defaults.SignalChannels.DebugBreakpoints = Reeve.Application.Abstractions.ClusterChannels.WorkflowDebugBreakpoints;
            workflows.Defaults.SignalChannels.DebugCommandAcks = Reeve.Application.Abstractions.ClusterChannels.WorkflowDebugCommandAcks;
            workflows.Defaults.Tracing.ActivitySourceName =
                Reeve.Application.Abstractions.WorkflowTelemetryNames.ActivitySource;
            workflows.ConfigureDbContext(options => options.UseNpgsql(boundConnectionString, npgsqlOptions =>
                npgsqlOptions.CommandTimeout(configuration.GetValue<int?>(CommandTimeoutConfigKey) ?? 30)));

            workflows.Seams.Metrics.Use<Automations.Seams.ReeveWorkflowMetrics>();
            workflows.Seams.NodeObserver.Use(
                sp => sp.GetRequiredService<Reeve.Application.Automations.IWorkflowExecutionNotifier>());
            workflows.Seams.AuditSink.Use<Automations.Seams.ReeveWorkflowAuditSink>(ServiceLifetime.Scoped);
            workflows.Seams.Authorization.Use<Automations.Seams.ReeveWorkflowAuthorization>(ServiceLifetime.Scoped);
            workflows.Seams.StartAdmission.Use(
                sp => new Automations.ReeveWorkflowStartAdmission(
                sp.GetRequiredService<Automations.IWorkflowEnabledGate>(), sp.GetRequiredService<Automations.IWorkflowScriptingStartGate>(),
                sp.GetRequiredService<Automations.IRetiringBlocksStartGate>()));
            workflows.Seams.NodeValidator.Use<Automations.Seams.ReeveWorkflowNodeValidator>();
            workflows.Seams.StartArgumentValidator.Use<Automations.Seams.ReeveWorkflowStartArgumentValidator>();
            workflows.Seams.ExecutionGate.Use(sp => new Automations.Seams.ReeveWorkflowExecutionGate(
                sp.GetRequiredService<Reeve.Application.Bootstrap.ISafeModeState>()));
            workflows.Seams.Blocks.Use(sp => sp.GetRequiredService<Automations.WorkflowBlockRegistry>());
            workflows.Seams.RunSlotGate.Use(sp => new Automations.Seams.ReeveRunSlotGate(
                sp.GetRequiredService<Reeve.Infrastructure.Cluster.Mutex.ClusterMutexProvider>(),
                sp.GetRequiredService<Reeve.Cluster.IReplicaPhase>(),
                sp.GetRequiredService<ILogger<Automations.Seams.ReeveRunSlotGate>>()));
            workflows.Seams.RunStateStore.Use(sp =>
                sp.GetRequiredService<Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore>());
            workflows.Seams.RunRecoveryStore.Use(sp =>
                new Reeve.Infrastructure.Workflows.ReeveWorkflowRunRecoveryStore(
                    sp.GetRequiredService<IServiceScopeFactory>()));
            workflows.Defaults.ResolveTimeZoneAsync = (services, cancellationToken) =>
                Automations.Seams.ReeveHomeTimeZone.ResolveAsync(
                    services.GetRequiredService<Reeve.Infrastructure.Household.Reconciling.HomeConfigProvider>(),
                    services.GetRequiredService<ILoggerFactory>()
                        .CreateLogger(Reeve.Application.Abstractions.WorkflowTelemetryNames.LoggerCategory),
                    cancellationToken);
            workflows.Seams.BlockSandbox.Use<Automations.Seams.ReeveWorkflowBlockSandbox>();
            services.AddWorkflowBlockFacadeScope();
            workflows.Defaults.AuditTransitions = ReadWorkflowOptions(configuration).Engine.AuditTransitions;
            workflows.Defaults.DurableSleepBlockTypeIds.Add("WaitForDuration");
            workflows.Seams.SuspensionStore.Use(sp => new Automations.Seams.ReeveWorkflowSuspensionStore(
                sp.GetRequiredService<Reeve.Application.Automations.IWorkflowSuspensionService>(),
                new ReeveWorkflow.EntityFrameworkCore.EfWorkflowSuspensionStore(
                    sp.GetRequiredService<IServiceScopeFactory>(), Automations.ReeveExpressionNamespaces.All)));
            workflows.Seams.SuspensionWakeSource.Use(
                sp => sp.GetRequiredService<Automations.Seams.ReeveWorkflowWakeSource>());
            workflows.Seams.FireDedup.Use(sp => new Automations.Seams.ReeveWorkflowFireDedup(
                sp.GetRequiredService<Cluster.WindowClaim>(), sp.GetRequiredService<Cluster.HolderWindowClaim>()));
            workflows.Seams.RunLockProvider.Use(
                sp => new Automations.Seams.ClusterWorkflowRunLockProvider(
                    sp.GetRequiredService<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>()));
            workflows.Seams.ClusterSignal.Use(sp => new Automations.Seams.MeteredWorkflowClusterSignal(
                new ReeveWorkflow.Redis.RedisWorkflowClusterSignal(
                    sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>(),
                    sp.GetRequiredService<ReeveWorkflow.Core.Hosting.WorkflowClusterIdentity>(),
                    sp.GetRequiredService<ILogger<ReeveWorkflow.Redis.RedisWorkflowClusterSignal>>()),
                sp.GetRequiredService<Reeve.Application.Telemetry.DomainMetrics>()));

            foreach (var record in Automations.ReevePortTypes.All)
                workflows.Seams.PortTypes.Add(record);
        })
        .AddPostgreSqlSchema()
        .AddWorkflowEngine(engine =>
        {
            var options = ReadWorkflowOptions(configuration);
            engine.TraceMode = options.TraceMode;
            engine.MaxPayloadValueBytes = options.MaxPayloadValueBytes;
            engine.SleepPollInterval = TimeSpan.FromSeconds(options.Engine.CancellationPollSeconds);
            engine.LoggerCategory = Reeve.Application.Abstractions.WorkflowTelemetryNames.LoggerCategory;
            engine.Recovery.Enabled = true;
            engine.Recovery.AbandonedAfter = Reeve.Infrastructure.Workflows.WorkflowExecutionStateStore.AbandonedAfter;
            engine.Recovery.SweepInterval = TimeSpan.FromSeconds(options.Engine.ResumeIntervalSeconds);
            engine.Recovery.BatchSize = options.Engine.ResumeMaxBatch;
            engine.Recovery.GiveUpOnRefusalAfter =
                TimeSpan.FromSeconds(options.Engine.RefusedReplayGiveUpAfterSeconds);
            engine.HandOverRunsOnStop = true;
            engine.DurableSleep.ParkWhenAtLeast = options.Engine.DurableSleepParkWhenAtLeastSeconds is { } parkSeconds
                ? TimeSpan.FromSeconds(parkSeconds)
                : null;
            engine.Waker = engine.Waker with
            {
                Enabled = true,
                Kinds = [.. WakerKinds],
                PollInterval = TimeSpan.FromSeconds(options.WaitPollIntervalSeconds)
            };
            engine.DefaultContainerTimeoutSeconds = options.Engine.ContainerTimeoutSeconds;
            engine.RetryOnlyIdempotentBlocks = options.Engine.RetryOnlyIdempotentBlocks;
            engine.FireDedupWindow = TimeSpan.FromSeconds(options.Engine.FireDedupWindowSeconds);
        })
        .AddWorkflowEditor(editor =>
            editor.Transaction.Use<Automations.Seams.ReeveWorkflowEditorTransaction>(ServiceLifetime.Scoped));

        services.AddSingleton<Automations.Seams.IWorkflowWriteLog, Automations.Seams.ChangeLogWorkflowWriteLog>();

        services.AddScoped<ReeveWorkflow.Core.Hosting.IWorkflowSecretCodec, WorkflowSecretCodec>();

        services.AddScoped<Automations.IWorkflowEnabledStates, Automations.EfWorkflowEnabledStates>();
        services.AddSingleton<Automations.IWorkflowEnabledGate, Automations.WorkflowEnabledGate>();

        services.AddSingleton(new ReeveWorkflow.EntityFrameworkCore.WorkflowSuspensionOptions
        {
            MaxStatePayloadBytes = Automations.WorkflowSuspensionService.MaxPayloadBytes
        });

        services.AddSingleton<ReeveWorkflow.EntityFrameworkCore.IWorkflowDbContextConfigurator,
            Persistence.WorkflowContextInterceptors>();
    }

    private static string SelectCookieOrPatScheme(Microsoft.AspNetCore.Http.HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return SessionCookieDefaults.SchemeName;
        }

        var trimmed = header.AsSpan().TrimStart();
        const string bearer = "Bearer ";
        if (trimmed.Length <= bearer.Length)
        {
            return SessionCookieDefaults.SchemeName;
        }

        if (!trimmed[..bearer.Length].Equals(bearer.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return SessionCookieDefaults.SchemeName;
        }

        var value = trimmed[bearer.Length..].TrimStart();
        return value.StartsWith(PatAuthenticationDefaults.TokenPrefix.AsSpan(), StringComparison.Ordinal)
            ? PatAuthenticationDefaults.SchemeName
            : SessionCookieDefaults.SchemeName;
    }

    private static WorkflowOptions ReadWorkflowOptions(IConfiguration configuration)
    {
        try
        {
            return configuration.GetSection(WorkflowOptions.SectionName).Get<WorkflowOptions>() ?? new();
        }
        catch (ArgumentOutOfRangeException e)
        {
            throw new InvalidOperationException(
                $"The '{WorkflowOptions.SectionName}' configuration section cannot be used: {e.Message}", e);
        }
    }

    internal static void RefuseAReplicaIdNoColumnHolds(string replicaId)
    {
        const int width = ReeveWorkflow.EntityFrameworkCore.WorkflowHostDefaultsOptions.ReplicaIdColumnWidth;
        if (replicaId.Length <= width)
            return;

        throw new InvalidOperationException(
            $"The workflow engine's replica id is {replicaId.Length} characters long, and the workflow store's "
            + $"owned_by_replica_id column holds {width}: shorten {ReplicaIdResolver.EnvironmentKey}, or "
            + $"{ReplicaIdResolver.WorkflowKey} when {ReplicaIdResolver.EnvironmentKey} is unset. "
            + "A longer one fails every one of those writes once a run is under way.");
    }

    private static void RegisterHelpers(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<HelpersOptions>()
            .Bind(configuration.GetSection(HelpersOptions.SectionName));

        services.AddSingleton(sp =>
        {
            var metrics = new Reeve.Infrastructure.Helpers.HelperMetrics(sp.GetRequiredService<IMeterFactory>());
            metrics.SetDependencyCountProvider(() =>
                (sp.GetRequiredService<Reeve.Cluster.IClusterGenerations>().Current?
                    .Get(Reeve.Infrastructure.Helpers.Reconciling.HelperReconciler.Type)
                    as Reeve.Infrastructure.Helpers.Reconciling.HelperState)?.DependencyRowCount ?? 0);
            return metrics;
        });
        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperGraphs>();
        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperGraphView>();
        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperEvaluationQueue>(sp =>
        {
            var meterFactory = sp.GetRequiredService<IMeterFactory>();
            var queue = new Reeve.Infrastructure.Helpers.HelperEvaluationQueue(meterFactory);
            var metrics = sp.GetRequiredService<Reeve.Infrastructure.Helpers.HelperMetrics>();
            metrics.SetQueueDepthProvider(() => queue.Count);
            return queue;
        });
        services.AddSingleton<Reeve.Application.Helpers.IHelperEvaluationQueue>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Helpers.HelperEvaluationQueue>());

        services.AddSingleton<ReeveWorkflow.Core.Expressions.IExpressionDependencyWalker,
            ReeveWorkflow.Core.Expressions.ExpressionDependencyWalker>();

        services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(sp =>
            new Reeve.Infrastructure.Helpers.DeviceNameChangeInterceptor(
                () => sp.GetRequiredService<Reeve.Application.Helpers.IHelperDeviceRenameHandler>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Reeve.Infrastructure.Helpers.DeviceNameChangeInterceptor>>()));

        services.AddSingleton<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>(
            _ => new Reeve.Infrastructure.Persistence.BuiltInAdministratorGuardInterceptor());

        services.AddHostedService<Reeve.Infrastructure.Helpers.HelperReevaluationDispatcher>();

        services.AddReeveUnit<Reeve.Infrastructure.Helpers.HelperTimeTickOwnedUnit>(
            Reeve.Infrastructure.Helpers.HelperTimeTickOwnedUnit.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services.AddSingleton<Reeve.Application.Helpers.IHelperDeviceRenameHandler,
            Reeve.Infrastructure.Helpers.HelperDeviceRenameHandler>();

        services.AddScoped<Reeve.Application.Helpers.IHelperExpressionSchemaProvider,
            Reeve.Infrastructure.Helpers.HelperExpressionSchemaProvider>();

        services.AddScoped<Reeve.Application.Helpers.IHelperExpressionPreviewService,
            Reeve.Infrastructure.Helpers.HelperExpressionPreviewService>();


        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperTypedTreeCache>();
        services.AddSingleton<Reeve.Infrastructure.Helpers.HelperEvaluationWorker>();
        services.AddHostedService(sp =>
            sp.GetRequiredService<Reeve.Infrastructure.Helpers.HelperEvaluationWorker>());

        services.AddSingleton<HelperService>();
        services.AddSingleton<IHelperService>(sp => sp.GetRequiredService<HelperService>());
        services.AddSingleton<IHelperResolver, HelperResolver>();
    }

    private static void RegisterAutomationPlugins(IServiceCollection services)
    {
        services.AddStandardWorkflowBlocks(blocks =>
        {
            blocks.Override<Automations.Blocks.SsrfGuardedHttpRequestBlockFactory>("HttpRequest");
            blocks.Override<Automations.Blocks.AuthorizingSubWorkflowBlockFactory>("SubWorkflow");
        });
        services.AddSingleton<IWorkflowBlockRegistration, BuiltInWorkflowBlocks>();
        services.AddSingleton<ITriggerPluginRegistration, BuiltInAutomationPlugins>();
    }

    private static void RegisterDiscovery(IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<DiscoveryOptions>()
            .Bind(configuration.GetSection(DiscoveryOptions.SectionName));

        services.AddSingleton<IDiscoveryProvider, MdnsDiscoveryProvider>();


        services.AddSingleton<Reeve.Infrastructure.Discovery.SessionDiscoveryCandidateProvider>();
        services.AddSingleton<Reeve.Infrastructure.Workloads.Gateway.IWorkloadDiscoveryCandidateSink>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Discovery.SessionDiscoveryCandidateProvider>());
        services.AddSingleton<IDiscoveryProvider>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Discovery.SessionDiscoveryCandidateProvider>());

        services.AddSingleton<DiscoveryService>();
        services.AddHostedService(sp => sp.GetRequiredService<DiscoveryService>());

        services.AddReeveJob<DiscoveryCleanupJob>(DiscoveryCleanupJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.Anywhere);

        services.AddScoped<Reeve.Application.Discovery.INodeHardwareInventoryStore,
            Reeve.Infrastructure.Discovery.NodeHardwareInventoryStore>();
        services.AddScoped<Reeve.Infrastructure.Discovery.HardwareInventoryIngestor>();
    }

    internal static IServiceCollection AddOidcOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<OidcOptions>()
            .Bind(configuration.GetSection(OidcOptions.SectionName))
            .ValidateAnnotations<OidcOptions, OidcOptionsAnnotationsValidator>(OidcOptions.SectionName)
            .ValidateOnStart();
        return services;
    }

    internal static IHttpClientBuilder AddOidcBackchannelClient(this IServiceCollection services)
    {
        services.TryAddTransient<Reeve.Egress.SafeRedirectHandler>();
        return services.AddHttpClient<IOidcBackchannelClient, OidcBackchannelClient>()
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var guard = sp.GetRequiredService<SsrfGuard>();
                var opts = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value;
                var privateMetadata = sp.GetRequiredService<IConfiguration>().GetValue<bool>(OidcBackchannelClient.AllowPrivateMetadataKey);
                return guard.CreateGuardedHandler(opts.ConnectTimeout, opts.RequestTimeout, allowAutoRedirect: false,
                    tlsSubsystem: "core:oidc", privateNetworkOpen: privateMetadata);
            })
            .AddEgressAttribution("core:oidc")
            .AddHttpMessageHandler<Reeve.Egress.SafeRedirectHandler>()
            .ConfigureHttpClient((sp, client) =>
                client.Timeout = sp.GetRequiredService<IOptions<SsrfGuardOptions>>().Value.RequestTimeout);
    }

    internal static IServiceCollection AddSsrfGuardOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<SsrfGuardOptions>()
            .Bind(configuration.GetSection(SsrfGuardOptions.SectionName))
            .ValidateOnStart();
        return services;
    }

    internal static IServiceCollection AddPluginsOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services
            .AddOptions<PluginsOptions>()
            .Bind(configuration.GetSection(PluginsOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<PluginsOptions>, PluginsOptionsValidator>();
        services
            .AddOptions<PluginEgressOptions>()
            .Bind(configuration.GetSection(PluginEgressOptions.SectionName))
            .Validate(
                options => options.MaxResponseContentBufferBytes is > 0 and <= int.MaxValue,
                $"{PluginEgressOptions.SectionName}:{nameof(PluginEgressOptions.MaxResponseContentBufferBytes)} must be between 1 and {int.MaxValue}.")
            .ValidateOnStart();
        return services;
    }

    internal static IServiceCollection AddNativePluginBoot(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddTrustedKeys(configuration);
        services.AddSingleton<InstalledPluginFiles>();
        services.AddSingleton<NativeBootLedger>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.Catalogue.NativePluginCatalogue(
            sp.GetRequiredService<InstalledPluginFiles>(),
            sp.GetRequiredService<ILogger<InstalledPluginFiles>>(),
            sp.GetRequiredService<Reeve.Application.Versioning.IHostRuntimeVersion>(),
            sp.GetRequiredService<IOptions<PluginsOptions>>().Value).ForgetStartVerdictsOnKeyChange(
                sp.GetRequiredService<ITrustedKeysRevalidationSignal>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Files.PluginFileHashCache>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes(
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Files.PluginFileHashCache>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPluginAssemblyHashes>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PluginAssemblyHashes>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Files.IPluginFileLists, Reeve.Infrastructure.Plugins.Pools.Files.PluginFileLists>();
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeVerification(
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PoolCalls>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Files.IPoolFileOffers>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Runtime.PluginRuntimeRecords>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeVerification>>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeVerification>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeVerification>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeJudge>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeVerification>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginFactories>();
        services.AddSingleton<NativePluginBoot>(sp => NativePluginBootReader.Read(
            sp.GetRequiredService<IOptions<PluginsOptions>>().Value,
            sp.GetRequiredService<InstalledPluginFiles>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Catalogue.NativePluginCatalogue>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginFactories>(),
            sp.GetRequiredService<NativeBootLedger>(),
            sp.GetRequiredService<ILogger<InstalledPluginFiles>>()));
        services.AddSingleton<PluginRegistry>(sp =>
        {
            var r = sp.GetRequiredService<NativePluginBoot>();
            var instancelessPluginTypeIds = new HashSet<string>(r.InstancelessPluginTypeIds, StringComparer.OrdinalIgnoreCase);
            instancelessPluginTypeIds.UnionWith(PluginRegistry.BuiltInInstancelessPluginTypeIds);
            return new PluginRegistry(
                matcherIndex: r.MatcherIndex,
                instancelessPluginTypeIds: instancelessPluginTypeIds,
                logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<PluginRegistry>(),
                versions: sp.GetRequiredService<NativeBootLedger>().FactoryVersions,
                instancelessVersions: sp.GetRequiredService<NativeBootLedger>().TypesWithoutFactory,
                factories: r.Factories);
        });
        return services;
    }

    public static IServiceCollection AddDeviceModelGate(this IServiceCollection services)
    {
        services.AddLogging();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceModelJobStore, Reeve.Infrastructure.Devices.ModelChanges.EfDeviceModelJobStore>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceModelGate, Reeve.Infrastructure.Devices.ModelChanges.DeviceModelGate>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceRehomeAnnouncer, Reeve.Infrastructure.Devices.ModelChanges.DeviceRehomeAnnouncer>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IDeviceExposureAnnouncer, Reeve.Infrastructure.Devices.ModelChanges.DeviceExposureAnnouncer>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IWorkflowDraftRewriter, Reeve.Infrastructure.Devices.ModelChanges.WorkflowDraftRewriter>();
        services.AddScoped<Reeve.Application.Devices.ModelChanges.IWorkflowInputDeclarations, Reeve.Infrastructure.Devices.ModelChanges.WorkflowInputDeclarations>();
        services.AddSingleton<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelJobSignal>();
        services.AddSingleton<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(sp => sp.GetRequiredService<Reeve.Infrastructure.Devices.ModelChanges.DeviceModelJobSignal>());
        return services;
    }

    internal static IServiceCollection AddClusterBus(this IServiceCollection services)
    {
        services.AddLogging();
        services.AddMetrics();
        services.TryAddSingleton<Reeve.Application.Telemetry.DomainMetrics>();
        services.AddOptions<Reeve.Infrastructure.Configuration.WorkflowOptions>();

        services.AddSingleton<Reeve.Infrastructure.Cluster.RedisClusterBus>(sp =>
            new Reeve.Infrastructure.Cluster.RedisClusterBus(
                redis: sp.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>(),
                replicaIdentity: sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
                metrics: sp.GetRequiredService<Reeve.Application.Telemetry.DomainMetrics>(),
                logger: sp.GetRequiredService<ILogger<Reeve.Infrastructure.Cluster.RedisClusterBus>>()));
        services.AddSingleton<Reeve.Application.Abstractions.IClusterBus>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Cluster.RedisClusterBus>());
        services.AddSingleton(sp => new Lazy<Reeve.Application.Abstractions.IClusterBus>(
            () => sp.GetRequiredService<Reeve.Application.Abstractions.IClusterBus>()));
        services.AddHostedService<Reeve.Infrastructure.Cluster.RedisClusterBusLifetime>();
        return services;
    }
}
