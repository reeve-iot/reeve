using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed class PoolViewerCutoff(Func<PooledBindings> bindings, Func<PoolHostObservers> observers, TimeProvider clock)
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);

    private readonly Dictionary<string, DateTimeOffset> lost = new(StringComparer.Ordinal);

    public void Pass(IReadOnlySet<string> known, IReadOnlySet<string> connected)
    {
        var now = clock.GetUtcNow();
        foreach (var poolId in lost.Keys.Where(poolId => !known.Contains(poolId) || connected.Contains(poolId)).ToList())
        {
            lost.Remove(poolId);
        }

        foreach (var poolId in known.Where(poolId => !connected.Contains(poolId)))
        {
            lost.TryAdd(poolId, now);
            if (now - lost[poolId] >= Grace)
            {
                bindings().UnbindViewers(observers().For(poolId).ReplicaId);
            }
        }
    }
}
