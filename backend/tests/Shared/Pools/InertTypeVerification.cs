using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Tests.Shared;

internal sealed class InertTypeVerification : IPooledTypeVerification
{
    public static InertTypeVerification Instance { get; } = new();

    public event Action<PooledTypeRefusal>? Refused
    {
        add { }
        remove { }
    }

    public Task EnsureAsync(string poolId, PooledTypeSource source, CancellationToken cancellationToken) => Task.CompletedTask;

    public void Forget(string pluginTypeId)
    {
    }
}
