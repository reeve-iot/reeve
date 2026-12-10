using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class FaultingTypeVerification : IPooledTypeVerification
{
    private Exception? fault;

    public event Action<PooledTypeRefusal>? Refused
    {
        add { }
        remove { }
    }

    public void FailWith(Exception exception) => Volatile.Write(ref fault, exception);

    public Task EnsureAsync(PoolReplica replica, PooledTypeSource source, CancellationToken cancellationToken) =>
        Volatile.Read(ref fault) is { } exception ? Task.FromException(exception) : Task.CompletedTask;

    public void Forget(string pluginTypeId)
    {
    }
}
