using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

public sealed class ObjectStorageReconciler(
    ReconcileDbContextFactory contexts,
    ObjectStorageProviderCatalog catalog,
    IManagedFeatures managed,
    RuntimeSettingsEncryptor encryptor,
    ILogger<ObjectStorageReconciler> logger) : IReconciler
{
    public const string Type = "object-storage";

    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        if (managed.Keys.Contains(FeatureKeys.ObjectStorage)) return new ReconcileResult(ObjectStorageProviderCatalog.Compose([]));
        using var db = contexts.Create(context);
        var rows = await db.Set<ObjectStorageProviderEntity>().AsNoTracking().ToListAsync(cancellationToken);
        var stored = rows
            .Select(row => ObjectStorageProviderStorage.Decode(row, encryptor, logger))
            .OfType<ObjectStorageProviderDefinition>()
            .ToList();
        return ResultOf(ObjectStorageProviderCatalog.Compose(stored));
    }

    internal ReconcileResult ResultOf(ObjectStorageConfig state) => new(state)
    {
        Deferred = (generation, _) =>
        {
            generation.TryActivate(Type, () => catalog.Install(state));
            return Task.CompletedTask;
        },
    };
}
