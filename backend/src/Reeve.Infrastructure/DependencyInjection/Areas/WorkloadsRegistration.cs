using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Workloads.Managed;
using Reeve.Workloads.DependencyInjection;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterWorkloadHostBoot(IServiceCollection services)
    {
        services.AddHostedService<Reeve.Infrastructure.Workloads.Consent.WorkloadHostBootStep>();
    }

    private static void RegisterApplications(IServiceCollection services)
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
    }

    private static ReeveWorkloadsBuilder RegisterWorkloadEngine(IServiceCollection services, IConfiguration configuration, string boundConnectionString)
    {
        return services
            .AddReeveWorkloads(configuration, ports => ports
                .Use<Reeve.Workloads.Abstractions.Providers.IWorkloadParameterReferenceResolver,
                    Reeve.Infrastructure.Secrets.WorkloadParameterReferenceResolver>(ServiceLifetime.Singleton)
                .Use<Reeve.Workloads.Abstractions.IWorkloadOrchestratorSettingsSource>(
                    sp => sp.GetRequiredService<Reeve.Infrastructure.Workloads.HostSettings.DatabaseWorkloadSettingsSource>(), ServiceLifetime.Singleton)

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
    }

    private static void RegisterWorkloadSettings(IServiceCollection services, IConfiguration configuration)
    {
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
        services.AddSingleton<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollTurns,
            Reeve.Infrastructure.Workloads.PluginRoll.PostgresPluginRollTurns>();
        services.AddScoped<Reeve.Application.Workloads.IPluginRollActions,
            Reeve.Infrastructure.Workloads.PluginRoll.PluginRollActions>();
        services.AddSingleton(new Reeve.Infrastructure.Workloads.PluginRoll.PluginRollMonotonicClock(TimeProvider.System));
        services.AddSingleton<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollFenceCheck,
            Reeve.Infrastructure.Workloads.PluginRoll.PluginRollFenceCheck>();
    }

    private static void RegisterWorkloadConsent(IServiceCollection services)
    {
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

        services.AddScoped<Reeve.Application.Workloads.IWorkloadSelfConfigService, Reeve.Infrastructure.Workloads.WorkloadSelfConfigService>();

        services.AddScoped<Reeve.Infrastructure.Workloads.IWorkloadSelfDiscoveryIngestService,
            Reeve.Infrastructure.Workloads.WorkloadSelfDiscoveryIngestService>();
    }

    private static void RegisterWorkloadJobs(IServiceCollection services, IConfiguration configuration)
    {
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
    }

    private static void RegisterModuleSwap(IServiceCollection services)
    {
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
    }

    private static void RegisterWorkloadHostPorts(IServiceCollection services, ReeveWorkloadsBuilder workloads)
    {
        workloads.ValidateHostPorts();

        services.AddSingleton(new Reeve.Infrastructure.Workloads.WorkloadDefaultedPortsReport
        {
            Defaulted = [.. workloads.DefaultedPorts],
            OnLibraryDefaults = workloads.FindHostPortsOnLibraryDefaults(),
        });
        services.AddHostedService<Reeve.Infrastructure.Workloads.WorkloadDefaultedPortsLogger>();
    }
}
