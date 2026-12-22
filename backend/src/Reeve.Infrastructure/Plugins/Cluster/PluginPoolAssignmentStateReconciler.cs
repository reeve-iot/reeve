using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginPoolAssignmentStateReconciler(ReconcileDbContextFactory dbFactory, IServiceProvider services) : IReconciler
{
    public string AggregateType => PluginPoolAssignmentState.AggregateType;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        await using var db = dbFactory.Create(context);
        var assignments = await db.PluginPoolAssignments.ToListAsync(cancellationToken).ConfigureAwait(false);
        var previous = context.Previous as PluginPoolAssignmentState;
        return ResultOf(PluginPoolAssignmentState.Build(assignments, previous), previous);
    }

    internal ReconcileResult ResultOf(PluginPoolAssignmentState state, PluginPoolAssignmentState? previous = null) => new(state)
    {
        Deferred = (_, superseded) => ((Func<Task>)(() => ((Func<Task<bool>>)(() => services.GetRequiredService<IPluginPoolAssignmentConvergence>().RunAsync(superseded)))
            .UntilSettledAsync(superseded))).AroundAsync(services),
    };
}
