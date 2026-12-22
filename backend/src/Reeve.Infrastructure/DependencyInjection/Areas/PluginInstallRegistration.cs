using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterPluginRepositories(IServiceCollection services, IConfiguration configuration)
    {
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
    }

    private static void RegisterPluginInstall(IServiceCollection services)
    {
        services.AddPluginOperations();
        services.AddSingleton(sp => new Reeve.Infrastructure.Plugins.PluginPoolCheck(
            sp.GetRequiredService<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeVerification>(),
            sp.GetRequiredService<Reeve.Application.Versioning.IHostRuntimeVersion>(),
            sp.GetRequiredService<ILogger<Reeve.Infrastructure.Plugins.PluginPoolCheck>>()));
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
    }

    private static void RegisterPluginRepositorySync(IServiceCollection services)
    {
        services.AddReeveJob<PluginRepositorySyncJob>(PluginRepositorySyncJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
    }
}
