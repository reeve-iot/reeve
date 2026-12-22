using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Repositories.Reconciling;

public sealed class IndexesReconciler(ReconcileDbContextFactory contexts) : IReconciler
{
    public const string Type = "indexes";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        return new ReconcileResult(await IndexesConfigGroup.LoadAsync(db, cancellationToken));
    }
}
