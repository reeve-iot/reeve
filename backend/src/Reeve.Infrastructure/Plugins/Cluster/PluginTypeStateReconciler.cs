using Microsoft.EntityFrameworkCore;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginTypeStateReconciler(ReconcileDbContextFactory dbFactory, IServiceProvider services) : IReconciler
{
    public string AggregateType => PluginTypeState.AggregateType;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        await using var db = dbFactory.Create(context);
        var installations = await db.PluginInstallations.ToListAsync(cancellationToken).ConfigureAwait(false);
        return new ReconcileResult(PluginTypeState.Build(installations))
        {
            Deferred = (_, _) =>
            {
                PooledEnsureTrigger.Ask(services);
                return Task.CompletedTask;
            },
        };
    }
}
