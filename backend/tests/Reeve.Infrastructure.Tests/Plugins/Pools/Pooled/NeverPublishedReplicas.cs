using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class NeverPublishedReplicas : IPoolReplicas
{
    public PoolReplica? TryGetLocal(string poolId) => null;

    public PoolReplica? Find(PoolReplicaId replicaId) => null;

    public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken) =>
        new TaskCompletionSource<PoolReplica>().Task.WaitAsync(cancellationToken);

    public void Abandon(PoolReplicaId replicaId, string reason)
    {
    }
}
