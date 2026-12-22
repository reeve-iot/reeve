using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

public static class ObjectStorageProviderBootCheck
{
    public static async Task EnforceAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        if (services.GetRequiredService<IManagedFeatures>().Keys.Contains(FeatureKeys.ObjectStorage))
        {
            await services.GetRequiredService<ManagedObjectStorageApplier>().EnforceAtBootAsync(cancellationToken);
            return;
        }

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var active = await ReadActiveAsync(db, cancellationToken);
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ObjectStorageProviderBootCheck));
        var encryptor = scope.ServiceProvider.GetRequiredService<RuntimeSettingsEncryptor>();
        var rows = await db.ObjectStorageProviders.AsNoTracking().ToListAsync(cancellationToken);
        var stored = rows
            .Select(row => ObjectStorageProviderStorage.Decode(row, encryptor, logger))
            .OfType<ObjectStorageProviderDefinition>();
        var config = ObjectStorageProviderCatalog.Compose(stored);
        if (config.Find(active) is null)
        {
            throw new ManagedConfigurationException(FeatureKeys.ObjectStorage, ManagedObjectStorageOptions.SectionName,
            [
                $"the active object storage provider '{active}' has no definition. Declare a provider with this name " +
                "under Managed:ObjectStorage, or start from a database whose active provider is 'db'.",
            ]);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var mayRecord = await ObjectStorageAuthority.TryTakeMigrationMutexAsync(db, cancellationToken);
        var refusals = await ProviderLocationLedger.CheckAsync(
            db, [ObjectStorageProviderDefinition.BuiltInDatabase], config, checkPresence: false, mayRecord,
            services.GetRequiredService<TimeProvider>().GetUtcNow(), cancellationToken);
        if (refusals.Count > 0)
        {
            throw new ManagedConfigurationException(FeatureKeys.ObjectStorage, ManagedObjectStorageOptions.SectionName,
                ["an object storage provider that holds data has moved since the last start: " + ManagedSections.Summarise(refusals)]);
        }

        await transaction.CommitAsync(cancellationToken);
        services.GetRequiredService<ObjectStorageProviderCatalog>().Install(config);
    }

    private static async Task<string> ReadActiveAsync(ReeveDbContext db, CancellationToken cancellationToken)
    {
        var raw = await db.RuntimeSettings
            .AsNoTracking()
            .Where(r => r.Category == ObjectStorageStateCache.RuntimeSettingsCategory && r.Key == ObjectStorageStateCache.ActiveBackendKey)
            .Select(r => r.Value)
            .FirstOrDefaultAsync(cancellationToken);
        return ActiveName(raw);
    }

    internal static string ActiveName(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return ObjectStorageProviderNames.Database;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.String && doc.RootElement.GetString() is { Length: > 0 } name
                ? name
                : ObjectStorageProviderNames.Database;
        }
        catch (JsonException)
        {
            return ObjectStorageProviderNames.Database;
        }
    }
}
