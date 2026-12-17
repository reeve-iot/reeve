using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal interface IPoolBindingReaper
{
    Task<IReadOnlyList<Guid>> PassAsync(IReadOnlySet<string> known, IReadOnlySet<string> connected, CancellationToken cancellationToken);
}

internal sealed class PoolBindingReaper(Func<IInstanceSpecSource> specs, Func<PoolHostObservers> observers, TimeProvider clock) : IPoolBindingReaper
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);

    [SingleNodeState("When this process first found each pool without a client, and which pools it already released the bindings of. A peer replica keeps its own, and a restarted process holds no binding to release.")]
    private readonly Dictionary<string, (DateTimeOffset Since, bool Reaped)> lost = new(StringComparer.Ordinal);

    [SingleNodeState("The instances whose bindings this process released for each pool, until the pool is connected again and they are handed back to be reloaded. A peer replica keeps its own, and a restarted process holds no binding to release.")]
    private readonly Dictionary<string, IReadOnlyList<Guid>> released = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<Guid>> PassAsync(IReadOnlySet<string> known, IReadOnlySet<string> connected, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var due = new List<string>();
        var reload = new List<Guid>();
        foreach (var poolId in known)
        {
            if (connected.Contains(poolId))
            {
                lost.Remove(poolId);
                if (released.Remove(poolId, out var instances))
                {
                    reload.AddRange(instances);
                }

                continue;
            }

            var entry = lost.TryGetValue(poolId, out var held) ? held : (Since: now, Reaped: false);
            if (!entry.Reaped && now - entry.Since >= Grace)
            {
                due.Add(poolId);
                entry = (entry.Since, true);
            }

            lost[poolId] = entry;
        }

        foreach (var poolId in lost.Keys.Where(poolId => !known.Contains(poolId)).ToList())
        {
            lost.Remove(poolId);
            released.Remove(poolId);
        }

        foreach (var poolId in due)
        {
            released[poolId] = await specs().ReleaseAllAsync(observers().For(poolId).ReplicaId).ConfigureAwait(false);
        }

        return reload;
    }
}
