using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class LateReplicas(IPoolReplicas inner) : IPoolReplicas
{
    private readonly TaskCompletionSource appears = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Asked => asked.Task;

    public void Appear() => appears.TrySetResult();

    public PoolReplica? TryGetLocal(string poolId) => appears.Task.IsCompleted ? inner.TryGetLocal(poolId) : null;

    public PoolReplica? Find(PoolReplicaId replicaId) => appears.Task.IsCompleted ? inner.Find(replicaId) : null;

    public void Abandon(PoolReplicaId replicaId, string reason) => inner.Abandon(replicaId, reason);

    public async Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken)
    {
        asked.TrySetResult();
        await appears.Task.WaitAsync(cancellationToken);
        return await inner.WaitForLocalAsync(poolId, cancellationToken);
    }
}
