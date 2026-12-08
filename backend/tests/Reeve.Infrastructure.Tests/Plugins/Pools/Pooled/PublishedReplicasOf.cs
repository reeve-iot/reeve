using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class PublishedReplicasOf : IPoolReplicas
{
    private readonly Lock gate = new();
    private readonly Dictionary<PoolReplicaId, PoolReplica> published = [];

    public PoolReplica Add(PoolReplica replica)
    {
        lock (gate)
        {
            published[replica.ReplicaId] = replica;
        }

        return replica;
    }

    public PoolReplica? TryGetLocal(string poolId)
    {
        lock (gate)
        {
            return published.Values.FirstOrDefault(replica => replica.PoolId == poolId && !replica.Lost.IsCancellationRequested);
        }
    }

    public PoolReplica? Find(PoolReplicaId replicaId)
    {
        lock (gate)
        {
            return published.GetValueOrDefault(replicaId);
        }
    }

    public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("The verification never waits for a replica.");

    public void Abandon(PoolReplicaId replicaId, string reason)
    {
        lock (gate)
        {
            published.Remove(replicaId);
        }
    }
}
