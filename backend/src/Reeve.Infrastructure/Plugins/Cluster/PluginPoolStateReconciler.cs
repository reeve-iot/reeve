using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.External;

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed class PluginPoolStateReconciler(ReconcileDbContextFactory dbFactory, IServiceProvider services) : IReconciler
{
    public string AggregateType => PluginPoolState.AggregateType;

    public async Task<ReconcileResult> ReconcileAsync(ReconcileContext context, CancellationToken cancellationToken)
    {
        await using var db = dbFactory.Create(context);
        var pools = await db.PluginPools.ToListAsync(cancellationToken).ConfigureAwait(false);
        return ResultOf(PluginPoolState.Build(pools, context.Previous as PluginPoolState));
    }

    internal ReconcileResult ResultOf(PluginPoolState state) => new(state)
    {
        Deferred = (_, superseded) =>
        {
            services.GetRequiredService<IPoolClientIntake>().Offer(state.TokenHashes);
            return services.GetRequiredService<IExternalPoolSessions>().CloseRevokedAsync(state.TokenHashes, superseded);
        },
    };
}
