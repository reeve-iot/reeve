using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.ObjectStorage.Providers;

public sealed class ObjectStorageReconciler(
    ReconcileDbContextFactory contexts,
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
        var rows = await ObjectStorageConfigGroup.LoadAsync(db, cancellationToken);
        return new ReconcileResult(ObjectStorageConfigGroup.Build(rows, encryptor, logger));
    }
}
