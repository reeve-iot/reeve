using Microsoft.EntityFrameworkCore;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginPoolAssignmentStateReconciler(ReconcileDbContextFactory dbFactory) : IReconciler
{
    public string AggregateType => PluginPoolAssignmentState.AggregateType;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        await using var db = dbFactory.Create(context);
        var assignments = await db.PluginPoolAssignments.ToListAsync(cancellationToken).ConfigureAwait(false);
        return new ReconcileResult(PluginPoolAssignmentState.Build(assignments, context.Previous as PluginPoolAssignmentState))
        {
            Deferred = (_, _) => Task.CompletedTask,
        };
    }
}
