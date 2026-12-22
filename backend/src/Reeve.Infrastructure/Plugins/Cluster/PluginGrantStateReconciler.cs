using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Integrations.MatterBridge;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginGrantStateReconciler(ReconcileDbContextFactory dbFactory, IServiceProvider services) : IReconciler
{
    public string AggregateType => PluginGrantConvergence.AggregateType;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        await using var db = dbFactory.Create(context);
        var grants = await db.PluginGrants.ToListAsync(cancellationToken).ConfigureAwait(false);
        var previous = context.Previous as PluginGrantState;
        var state = PluginGrantState.Build(grants, previous);

        return ResultOf(state);
    }

    internal ReconcileResult ResultOf(PluginGrantState state) => new(state)
    {
        Deferred = async (generation, superseded) =>
        {
            var matter = services.GetRequiredService<MatterBridgeStateSignal>();
            PooledEnsureTrigger.Ask(services);
            var convergence = services.GetRequiredService<IPluginGrantConvergence>();
            var run = ((Func<Task<bool>>)(() => convergence.RunAsync(PluginConfigView.Of(generation), superseded))).UntilSettledAsync(superseded);
            List<Exception> failures = [];
            try { matter.Raise(); }
            catch (Exception exception) { failures.Add(exception); }
            try { await run.AfterAsync(services).ConfigureAwait(false); }
            catch (Exception exception) { failures.Add(exception); }
            if (failures.Count > 0) throw new AggregateException(failures).Flatten();
        },
    };
}
