using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Helpers.Reconciling;

public sealed class HelperReconciler(ReconcileDbContextFactory contexts) : IReconciler
{
    public const string Type = "helper";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        var (helpers, dependencies) = await HelperStateLoader.LoadAsync(db, cancellationToken);
        return new ReconcileResult(HelperState.Load(helpers, dependencies));
    }
}
