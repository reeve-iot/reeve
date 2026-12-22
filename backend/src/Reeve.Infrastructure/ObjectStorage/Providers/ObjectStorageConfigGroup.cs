using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

public static class ObjectStorageConfigGroup
{
    public static IServiceCollection AddObjectStorageConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<List<ObjectStorageProviderEntity>, ObjectStorageConfig>(
            ConfigGroup.ObjectStorage,
            (read, ct) => LoadAsync(read.Db, ct),
            sp =>
            {
                var encryptor = sp.GetRequiredService<RuntimeSettingsEncryptor>();
                var logger = sp.GetRequiredService<ILogger<ObjectStorageProviderCatalog>>();
                return (rows, _) => Build(rows, encryptor, logger);
            });

    internal static Task<List<ObjectStorageProviderEntity>> LoadAsync(ReeveDbContext db, CancellationToken cancellationToken) =>
        db.ObjectStorageProviders.AsNoTracking()
            .OrderBy(row => row.Name)
            .Select(row => new ObjectStorageProviderEntity
            {
                Name = row.Name,
                Kind = row.Kind,
                Settings = row.Settings,
                SecretCiphertext = row.SecretCiphertext,
            })
            .ToListAsync(cancellationToken);

    internal static ObjectStorageConfig Build(
        IEnumerable<ObjectStorageProviderEntity> rows, RuntimeSettingsEncryptor encryptor, ILogger logger) =>
        ObjectStorageProviderCatalog.Compose(rows
            .Select(row => ObjectStorageProviderStorage.Decode(row, encryptor, logger))
            .OfType<ObjectStorageProviderDefinition>());
}
