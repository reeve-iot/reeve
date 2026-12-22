using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Reeve.Application.Blueprints;
using Reeve.Application.Widgets;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Blueprints;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Widgets;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterRepositoryAccess(IServiceCollection services, IConfiguration configuration)
    {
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
        services.AddBackendCluster();
        services.AddSingleton<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs, Reeve.Infrastructure.Repositories.Sync.RepositorySyncs>();
        services.AddScoped<Reeve.Infrastructure.Repositories.Sync.RepositorySyncWork>();
        services.AddScoped<Reeve.Infrastructure.Repositories.ManagedIndexRows>();
        services.AddSingleton<Reeve.Infrastructure.Repositories.ManagedIndexesSignal>();
        services.AddScoped<Reeve.Application.Repositories.IResourceIndexService,
            Reeve.Infrastructure.Repositories.ResourceIndexService>();
        services.Configure<Reeve.Infrastructure.Repositories.ResourceIndexOptions>(
            configuration.GetSection(Reeve.Infrastructure.Repositories.ResourceIndexOptions.SectionName));
        services.AddReeveJob<Reeve.Infrastructure.Repositories.ResourceIndexSyncJob>(Reeve.Infrastructure.Repositories.ResourceIndexSyncJob.Key, Reeve.Infrastructure.Cluster.Units.SafeModeCapability.NotInSafeMode);
    }

    private static void RegisterBlueprints(IServiceCollection services, IConfiguration configuration)
    {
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
    }

    private static void RegisterWidgets(IServiceCollection services, IConfiguration configuration)
    {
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
    }
}
