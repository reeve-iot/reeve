using Microsoft.EntityFrameworkCore;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginPoolStateReconciler(ReconcileDbContextFactory dbFactory) : IReconciler
{
    public string AggregateType => PluginPoolState.AggregateType;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        await using var db = dbFactory.Create(context);
        var pools = await db.PluginPools.ToListAsync(cancellationToken).ConfigureAwait(false);
        return new ReconcileResult(PluginPoolState.Build(pools, context.Previous as PluginPoolState));
    }
}
