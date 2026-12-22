using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal interface IPoolApplies
{
    Task<PoolApplied> ApplyAsync(string poolId, CancellationToken cancellationToken);
}

internal sealed class PoolApplies(IBackendCluster cluster, BackendReplicas replicas, PooledProxies proxies, Func<IPoolObservationSink> sink, TimeProvider clock) : IPoolApplies
{
    public static readonly TimeSpan HandOverDelay = TimeSpan.FromSeconds(1);

    public async Task<PoolApplied> ApplyAsync(string poolId, CancellationToken cancellationToken)
    {
        var pool = cluster.Grains.GetGrain<IPoolGrain>(poolId);
        var applied = await PreferHereAsync(pool, cancellationToken).ConfigureAwait(false);
        if (applied is PoolApplied.NotConnected)
        {
            await Task.Delay(HandOverDelay, clock, cancellationToken).ConfigureAwait(false);
            applied = await PreferHereAsync(pool, cancellationToken).ConfigureAwait(false);
        }

        if (applied is PoolApplied.Observed observed)
        {
            proxies.Apply(poolId, observed.Observation);
            sink().Apply(poolId, observed.Observation);
            sink().Refuse(poolId, observed.Refused);
        }

        return applied;
    }

    private async Task<PoolApplied> PreferHereAsync(IPoolGrain pool, CancellationToken cancellationToken)
    {
        RequestContext.Set(IPlacementDirector.PlacementHintKey, replicas.AddressOf(replicas.Self.ReplicaId)!);
        return await pool.Apply().WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
