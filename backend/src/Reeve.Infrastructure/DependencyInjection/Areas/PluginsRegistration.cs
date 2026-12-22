using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Application.Repairs;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterNativePlugins(IServiceCollection services)
    {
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
    }

    private static void RegisterPluginHostServices(IServiceCollection services, IConfiguration configuration)
    {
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
    }

    private static void RegisterPluginInstances(IServiceCollection services)
    {
        services.AddSingleton<Reeve.Infrastructure.Cluster.Generations.PluginConfigView>();
        services.AddSingleton<Reeve.Application.Generations.IConfigView<Reeve.Infrastructure.Plugins.Cluster.PluginConfig>>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Cluster.Generations.PluginConfigView>());
        services.AddSingleton<Reeve.Infrastructure.Cluster.Generations.IGenerationView>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Cluster.Generations.PluginConfigView>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginAssemblyPaths,
            Reeve.Infrastructure.Plugins.InstalledAssemblyPaths>();
        services.AddSingleton<PluginInstanceManager>();
        services.AddSingleton<IPluginInstanceManager>(sp => sp.GetRequiredService<PluginInstanceManager>());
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
    }

    private static void RegisterPluginRecovery(IServiceCollection services)
    {
        services.AddHostedService<Reeve.Infrastructure.Plugins.PluginInstanceRecoveryHostedService>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginInstanceOutageRecorder>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginInstanceOutageDrain>(
            sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstanceOutageRecorder>());
        services.AddHostedService(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.PluginInstanceOutageRecorder>());
    }

    private static void RegisterPluginAssemblyWatch(IServiceCollection services)
    {
        services.AddSingleton<PluginAssemblyChangeStore>();
        services.AddSingleton<IPluginAssemblyChangeStore>(sp => sp.GetRequiredService<PluginAssemblyChangeStore>());
        services.AddHostedService<PluginAssemblyWatcher>();
    }

    private static void RegisterPluginReleaseManifests(IServiceCollection services)
    {
        services.AddScoped<Reeve.Infrastructure.Workloads.IPluginReleaseManifests,
            Reeve.Infrastructure.Workloads.EfPluginReleaseManifests>();
        services.AddScoped<Reeve.Infrastructure.Workloads.IRegistryCredentialCandidates,
            Reeve.Infrastructure.Workloads.EfRegistryCredentialCandidates>();
    }

    private static void RegisterPluginManagement(IServiceCollection services, IConfiguration configuration)
    {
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
        services.AddSingleton<Reeve.Infrastructure.Plugins.ConfigFlow.ConfigFlowEndHookRunner>();
        services.AddSingleton<IConfigFlowEndNotifier>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.ConfigFlow.ConfigFlowEndHookRunner>());
        services.AddReeveJob<ConfigFlowReconciliationJob>(ConfigFlowReconciliationJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);

        services.AddSingleton<IRepairFlowSessionStore, Reeve.Infrastructure.Plugins.Repairs.RedisRepairFlowSessionStore>();

        services.AddSingleton<IRepairFlowOrchestrator, Reeve.Infrastructure.Plugins.Repairs.RepairFlowOrchestrator>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.Repairs.IRepairFlowHostServicesFactory, Reeve.Infrastructure.Plugins.Repairs.RepairFlowHostServicesFactory>();
    }

    private static void RegisterPluginOAuth(IServiceCollection services, IConfiguration configuration)
    {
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
        Reeve.Infrastructure.Plugins.Builds.PluginBuildsRegistration.AddPluginBuilds(services);
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeVerification(
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.PoolFailures>(),
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Builds.IPluginBuilds>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Runtime.PluginRuntimeRecords>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Envelope.GrainPoolCallers>(),
            () => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Envelope.IPoolObserverRegistrations>(),
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>().ReplicaId,
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeVerification>>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeVerification>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeVerification>());
        services.AddSingleton<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeJudge>(sp => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTypeVerification>());
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras.ViewerHomes(
            sp.GetRequiredService<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            poolId => sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Envelope.PoolObserverRegistrar>().IsRegistered(poolId)));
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
}
