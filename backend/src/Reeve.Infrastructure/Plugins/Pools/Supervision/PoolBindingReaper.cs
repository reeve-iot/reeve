using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Grains;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed record ReapedInstance(string PoolId, Guid InstanceId, long? Incarnation);

internal interface IPoolBindingReaper
{
    Task<IReadOnlyList<ReapedInstance>> PassAsync(IReadOnlySet<string> known, IReadOnlySet<string> connected, CancellationToken cancellationToken);

    void PutBack(ReapedInstance instance);

    IReadOnlyList<ReapedInstance> Orphaned(string poolId, PoolObserved observed);
}

internal sealed class PoolBindingReaper(Func<IInstanceSpecSource> specs, Func<PoolHostObservers> observers, Func<Guid, long?> incarnationOf, string replicaId, TimeProvider clock) : IPoolBindingReaper
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);

    [SingleNodeState("When this process first found each pool without a client, and which pools it already released the bindings of. A peer replica keeps its own, and a restarted process holds no binding to release.")]
    private readonly Dictionary<string, (DateTimeOffset Since, bool Reaped)> lost = new(StringComparer.Ordinal);

    private readonly Lock gate = new();

    [SingleNodeState("The instances whose bindings this process released for each pool, until the pool is connected again and they are handed back to be reloaded. A peer replica keeps its own, and a restarted process holds no binding to release.")]
    private readonly Dictionary<string, List<ReapedInstance>> released = new(StringComparer.Ordinal);

    [SingleNodeState("The incarnation of each instance homed on this replica that this process found running without its binding and asked to reload. A peer replica keeps its own, and a restarted process asks again for what its former run issued.")]
    private readonly Dictionary<Guid, long> reissued = [];

    public async Task<IReadOnlyList<ReapedInstance>> PassAsync(IReadOnlySet<string> known, IReadOnlySet<string> connected, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var due = new List<string>();
        var reload = new List<ReapedInstance>();
        foreach (var poolId in known)
        {
            if (connected.Contains(poolId))
            {
                lost.Remove(poolId);
                lock (gate)
                {
                    if (released.Remove(poolId, out var instances))
                    {
                        reload.AddRange(instances);
                    }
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
            lock (gate)
            {
                released.Remove(poolId);
            }
        }

        foreach (var poolId in due)
        {
            var instances = await specs().ReleaseAllAsync(observers().For(poolId).ReplicaId).ConfigureAwait(false);
            lock (gate)
            {
                released[poolId] = [.. instances.Select(instanceId => new ReapedInstance(poolId, instanceId, incarnationOf(instanceId)))];
            }
        }

        return reload;
    }

    public IReadOnlyList<ReapedInstance> Orphaned(string poolId, PoolObserved observed)
    {
        var observer = observers().For(poolId).ReplicaId;
        var orphaned = new List<ReapedInstance>();
        lock (gate)
        {
            foreach (var instance in observed.Instances)
            {
                if (instance.State is InstanceState.Running running
                    && string.Equals(running.HomeReplicaId, replicaId, StringComparison.Ordinal)
                    && !(reissued.TryGetValue(instance.InstanceId, out var asked) && asked == running.Incarnation)
                    && !specs().Holds(instance.InstanceId, observer))
                {
                    reissued[instance.InstanceId] = running.Incarnation;
                    orphaned.Add(new ReapedInstance(poolId, instance.InstanceId, running.Incarnation));
                }
            }
        }

        return orphaned;
    }

    public void PutBack(ReapedInstance instance)
    {
        lock (gate)
        {
            if (!released.TryGetValue(instance.PoolId, out var instances))
            {
                released[instance.PoolId] = instances = [];
            }

            instances.Add(instance);
        }
    }
}
