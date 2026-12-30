using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal interface IPoolApplies
{
    Task<PoolApplied> ApplyAsync(string poolId, CancellationToken cancellationToken);

    Task<PoolApplied> KeepAsync(string poolId, CancellationToken cancellationToken);
}

internal sealed class PoolApplies(IBackendCluster cluster, BackendReplicas replicas, PooledProxies proxies, Func<IPoolObservationSink> sink, TimeProvider clock) : IPoolApplies
{
    public static readonly TimeSpan HandOverDelay = TimeSpan.FromSeconds(1);

    public Task<PoolApplied> ApplyAsync(string poolId, CancellationToken cancellationToken) =>
        AskAsync(poolId, pool => pool.Apply(), cancellationToken);

    public Task<PoolApplied> KeepAsync(string poolId, CancellationToken cancellationToken) =>
        AskAsync(poolId, pool => pool.Keep(), cancellationToken);

    private async Task<PoolApplied> AskAsync(string poolId, Func<IPoolGrain, Task<PoolApplied>> ask, CancellationToken cancellationToken)
    {
        var pool = cluster.Grains.GetGrain<IPoolGrain>(poolId);
        var applied = await PreferHereAsync(pool, ask, cancellationToken).ConfigureAwait(false);
        if (applied is PoolApplied.NotConnected)
        {
            await Task.Delay(HandOverDelay, clock, cancellationToken).ConfigureAwait(false);
            applied = await PreferHereAsync(pool, ask, cancellationToken).ConfigureAwait(false);
        }

        if (applied is PoolApplied.Observed observed)
        {
            proxies.Apply(poolId, observed.Observation);
            sink().Apply(poolId, observed.Observation);
            sink().Refuse(poolId, observed.Refused);
        }

        return applied;
    }

    private async Task<PoolApplied> PreferHereAsync(IPoolGrain pool, Func<IPoolGrain, Task<PoolApplied>> ask, CancellationToken cancellationToken)
    {
        RequestContext.Set(IPlacementDirector.PlacementHintKey, replicas.AddressOf(replicas.Self.ReplicaId)!);
        return await ask(pool).WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
