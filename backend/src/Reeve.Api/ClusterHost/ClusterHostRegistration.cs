using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Cluster.AspNetCore;
using Reeve.Cluster.Redis;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration.Features;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Repositories.Reconciling;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Security.Reconciling;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Workflows.Reconciling;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cameras.MediaPlane.Reconciling;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.HostWindow;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Cluster.Slots;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Integrations.MatterBridge.Reconciling;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Utility.Reconciling;
using Reeve.Infrastructure.Workloads.Reconciling;

namespace Reeve.Api.ClusterHost;

internal static class ClusterHostRegistration
{
    public static IServiceCollection AddReeveClusterHost(
        this IServiceCollection services, IConfiguration configuration, StartupWatchdog watchdog, bool migrateOnly, bool joinsCluster = true)
    {
        services.AddSingleton<IHostedService>(new PauseStartupWatchdog(watchdog));

        services.AddSingleton<IHostedService, RedisStartupValidator>(
            sp => ActivatorUtilities.CreateInstance<RedisStartupValidator>(sp, TimeProvider.System));

        services.AddSingleton<IHostedService, SafeModeCapabilityAdvertiser>();
        services.AddReeveCluster(
            new ClusterPorts(ReeveReconcilers.Declared, typeof(ReeveFenceSink)),
            options => Configure(options, configuration));
        DecorateSlots(services);

        services.TryAddSingleton(sp => HostWindowIdentity.Read(
            sp.GetRequiredService<Reeve.Application.Versioning.IAppVersionProvider>().InformationalVersion, typeof(Program).Assembly, joinsCluster));
        services.AddSingleton<IHostWindowCheck, HostWindowCheck>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ClusterOptions>,
            Reeve.Infrastructure.Cluster.ReplicaStatus.ReeveStatusTimingValidator>());
        services.AddReeveClusterAspNetCore(options => options.WriteError = ReeveClusterErrorWriter.WriteAsync);
        services.AddHostedService(sp => sp.GetRequiredService<Reeve.Infrastructure.Cluster.Ask.ReeveMemberAskDispatcher>());
        services.AddClusterMutex(configuration);
        services.AddOidcRefreshLease();

        services.AddReeveClusterCapture();
        services.AddGenerationReaders();
        services.AddConfigView<DeviceState>(DeviceReconciler.Type);
        services.AddConfigView<AccessState>(AccessReconciler.Type);
        services.AddConfigView<HelperState>(HelperReconciler.Type);
        services.AddConfigView<UtilityMeterState>(UtilityMeterReconciler.Type);
        services.AddConfigView<WorkloadSettingsState>(WorkloadSettingsReconciler.Type);
        services.AddConfigView<AutomationState>(AutomationReconciler.Type);
        services.AddConfigView<WorkflowState>(WorkflowReconciler.Type);
        services.AddConfigView<OidcConfig>(OidcReconciler.Type);
        services.AddOidcFeatureConfig(configuration);
        services.AddConfigView<StoredMediaPlaneSwitches>(MediaPlaneReconciler.Type);
        services.AddFeatureConfig(FeatureKeys.MediaPlane, configuration, ManagedMediaPlane.Binding);
        services.AddConfigView<MatterBridgeState>(MatterBridgeReconciler.Type);
        services.AddConfigView<AppliedSnapshotState>(AppliedSnapshotReconciler.Type);
        services.AddConfigView<PluginTypeState>("plugin_type");
        services.AddConfigView<EgressAllowlistSnapshot>(EgressReconciler.Type);
        services.AddFeatureConfig(FeatureKeys.Egress, configuration, ManagedEgress.Binding);
        services.AddConfigView<HomeConfig>(HomeReconciler.Type);
        services.AddHomeFeatureConfig(configuration);
        services.AddConfigView<IndexesConfig>(IndexesReconciler.Type);
        services.AddFeatureConfig(FeatureKeys.Indexes, configuration, Reeve.Infrastructure.Repositories.ManagedIndexes.CreateBinding(configuration));
        services.AddConfigView<ObjectStorageConfig>(ObjectStorageReconciler.Type);
        services.AddFeatureConfig(FeatureKeys.ObjectStorage, configuration, ManagedObjectStorage.Binding);

        services.AddHostedService<ReplicaReadmissionHostedService>();

        if (!migrateOnly)
        {
            services.AddSingleton<IHostedService, Reeve.Infrastructure.Configuration.Snapshots.AppliedSnapshotUnmanageService>();
            services.AddClusterAskAuthentication(configuration);
            services.AddReeveClusterRedis(options =>
            {
                ReadAskAuthentication(configuration).ApplyTo(options);
                options.AskMaxPayloadBytes = Reeve.Infrastructure.Cluster.ClusterAskReplicaRequestRelay.MaxPayload;
            });
            services.AddReeveClusterRedisClaims(OnRedisUnavailable.Grant);
        }

        services.AddSingleton<IHostedService>(new ResumeStartupWatchdog(watchdog));
        return services;
    }

    private static void AddClusterAskAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ClusterAskAuthenticationOptions>()
            .Bind(configuration.GetSection(ClusterAskAuthenticationOptions.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ClusterAskAuthenticationOptions>,
            ClusterAskAuthenticationOptionsValidator>());
    }

    private static ClusterAskAuthenticationOptions ReadAskAuthentication(IConfiguration configuration)
    {
        var options = new ClusterAskAuthenticationOptions();
        configuration.GetSection(ClusterAskAuthenticationOptions.SectionName).Bind(options);
        return options;
    }

    private static void DecorateSlots(IServiceCollection services)
    {
        var original = services.Last(d => d.ServiceType == typeof(IClusterSlots));
        var create = original.ImplementationFactory
            ?? throw new InvalidOperationException("The cluster library registers IClusterSlots by factory.");
        services.Remove(original);
        services.AddSingleton<IClusterSlots>(sp => new DeadlockRetryingClusterSlots(
            (IClusterSlots)create(sp), sp.GetRequiredService<ILogger<DeadlockRetryingClusterSlots>>()));
    }

    private static void Configure(ClusterOptions options, IConfiguration configuration)
    {
        options.ReconcileTimeout = TimeSpan.FromSeconds(15);
        options.ProxyReadTimeout = TimeSpan.FromSeconds(120);
        options.ActionTimeBudget = TimeSpan.FromSeconds(55);
        configuration.GetSection(ClusterOptions.SectionName).Bind(options);
        options.ReplicaId = ReplicaIdResolver.Require(configuration);
        options.ConnectionString = ClusterConnectionString(configuration);
    }

    private static string? ClusterConnectionString(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("PrimaryDatabase");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return connectionString;
        }

        var builder = PrimaryConnectionString.Bound(configuration, connectionString);
        builder.ApplicationName = string.IsNullOrEmpty(builder.ApplicationName) ? "reeve-cluster" : builder.ApplicationName + "-cluster";
        return builder.ConnectionString;
    }
}
