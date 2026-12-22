using System.Collections.Frozen;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Utility.Reconciling;

public sealed class UtilityMeterReconciler(ReconcileDbContextFactory contexts) : IReconciler
{
    public const string Type = "utility_meter";
    public string AggregateType => Type;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        using var db = contexts.Create(context);
        var rows = await UtilityMeterStateLoader.LoadAsync(db, cancellationToken);
        return new ReconcileResult(new UtilityMeterState(rows.ToFrozenSet()));
    }
}
