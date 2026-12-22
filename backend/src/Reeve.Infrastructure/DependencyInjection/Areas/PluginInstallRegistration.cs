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
        services.AddSingleton<Reeve.Infrastructure.Plugins.RejectedOciTagMemo>();
        services.AddScoped<PluginRepositoryService>();
        services.AddScoped<Reeve.Application.Plugins.IPluginRepositoryService>(sp => sp.GetRequiredService<PluginRepositoryService>());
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
        services.AddSingleton<Reeve.Infrastructure.Workloads.WorkloadManifestParseMemo>();

        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginArtifactRePull>(
            sp => new Reeve.Infrastructure.Plugins.ScopedArtifactRePull(sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginInstallGate,
            Reeve.Infrastructure.Plugins.PluginInstallInFlight>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginTypeActivationGate>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.PluginDirectoriesInUse>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginVersionPruner,
            Reeve.Infrastructure.Plugins.PluginVersionPruner>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IPluginArtifactRetention,
            Reeve.Infrastructure.Plugins.PluginArtifactRetention>();
        services.AddSingleton<Reeve.Infrastructure.Plugins.IInstalledPluginTypeResolver,
            Reeve.Infrastructure.Plugins.InstalledPluginTypeResolver>();

        services.AddScoped<Reeve.Application.Plugins.IPluginMarketplaceService>(sp => sp.GetRequiredService<PluginMarketplaceService>());
        services.AddScoped<PluginMarketplaceService>();
        services.AddScoped<Reeve.Application.Plugins.IPluginPermissionsService, Reeve.Infrastructure.Plugins.PluginPermissionsService>();
    }

    private static void RegisterPluginRepositorySync(IServiceCollection services)
    {
        services.AddReeveJob<PluginRepositorySyncJob>(PluginRepositorySyncJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
    }
}
