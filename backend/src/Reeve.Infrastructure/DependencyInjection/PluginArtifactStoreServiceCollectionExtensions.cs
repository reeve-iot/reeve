using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.DependencyInjection;

internal static class PluginArtifactStoreServiceCollectionExtensions
{
    internal const string ArtifactSubsystem = "plugin-artifacts";

    internal const string ArtifactNamespaceKey = ObjectStorageProvider.CoreNamespacePrefix + ArtifactSubsystem;

    public static IServiceCollection AddPluginArtifactStore(this IServiceCollection services)
    {
        services.AddKeyedScoped<IObjectStorage>(ArtifactNamespaceKey, (sp, _) =>
            ScopedObjectStorageAdapter.ForCore(sp.GetRequiredService<IServiceScopeFactory>(), ArtifactSubsystem));

        services.AddScoped<IPluginArtifactStore>(sp => new PluginArtifactStore(
            sp.GetRequiredKeyedService<IObjectStorage>(ArtifactNamespaceKey)));

        return services;
    }
}
