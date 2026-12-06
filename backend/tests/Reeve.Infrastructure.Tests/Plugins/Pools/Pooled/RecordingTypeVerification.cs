using System.Collections.Concurrent;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class RecordingTypeVerification : IPooledTypeVerification
{
    private readonly ConcurrentQueue<string> poolIds = new();

    public IReadOnlyCollection<string> VerifiedPools => [.. poolIds];

    public event Action<PooledTypeRefusal>? Refused
    {
        add { }
        remove { }
    }

    public Task EnsureAsync(PoolReplica replica, PooledTypeSource source, CancellationToken cancellationToken)
    {
        poolIds.Enqueue(replica.PoolId);
        return Task.CompletedTask;
    }

    public void Forget(string pluginTypeId)
    {
    }
}
