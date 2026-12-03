using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class ObservedReplicas(IPoolReplicas inner) : IPoolReplicas
{
    private readonly TaskCompletionSource served = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task FirstServedAsync(TimeSpan guard) => served.Task.WaitAsync(guard);

    public PoolReplica? TryGetLocal(string poolId) => inner.TryGetLocal(poolId);

    public PoolReplica? Find(PoolReplicaId replicaId) => inner.Find(replicaId);

    public void Abandon(PoolReplicaId replicaId, string reason) => inner.Abandon(replicaId, reason);

    public async Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken)
    {
        var replica = await inner.WaitForLocalAsync(poolId, cancellationToken).ConfigureAwait(false);
        served.TrySetResult();
        return replica;
    }
}
