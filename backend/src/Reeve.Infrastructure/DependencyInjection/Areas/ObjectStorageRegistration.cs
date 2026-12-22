using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.ObjectStorage.Providers;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterObjectStorage(IServiceCollection services)
    {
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
    }
}
