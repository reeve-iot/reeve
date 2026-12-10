using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class ControllableReplicas : IPoolReplicas, IPoolPublications, IDisposable
{
    private sealed class Observation(ControllableReplicas owner, Action<PoolReplica> published) : IDisposable
    {
        internal Action<PoolReplica> Published { get; } = published;

        public void Dispose() => owner.Remove(this);
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, PoolReplica> current = [];
    private readonly Dictionary<string, TaskCompletionSource<PoolReplica>> published = [];
    private readonly Dictionary<PoolReplicaId, CancellationTokenSource> sources = [];
    private readonly Dictionary<PoolReplicaId, TaskCompletionSource> observed = [];
    private readonly List<Observation> observers = [];

    public PoolReplica? TryGetLocal(string poolId)
    {
        lock (gate)
        {
            return current.GetValueOrDefault(poolId);
        }
    }

    public PoolReplica? Find(PoolReplicaId replicaId)
    {
        lock (gate)
        {
            return current.Values.FirstOrDefault(replica => replica.ReplicaId == replicaId);
        }
    }

    public IReadOnlyList<PoolReplica> Published
    {
        get
        {
            lock (gate)
            {
                return [.. current.Values];
            }
        }
    }

    public List<(PoolReplicaId ReplicaId, string Reason)> Abandoned { get; } = [];

    public void Abandon(PoolReplicaId replicaId, string reason)
    {
        lock (gate)
        {
            Abandoned.Add((replicaId, reason));
        }
    }

    public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return current.TryGetValue(poolId, out var replica) ? Task.FromResult(replica) : WaiterOf(poolId).Task.WaitAsync(cancellationToken);
        }
    }

    public IDisposable Observe(Action<PoolReplica> callback)
    {
        var observation = new Observation(this, callback);
        List<PoolReplica> now;
        lock (gate)
        {
            observers.Add(observation);
            now = [.. current.Values];
        }

        foreach (var replica in now)
        {
            Notify(observation, replica);
        }

        return observation;
    }

    public Task ObservedAsync(PoolReplica replica)
    {
        lock (gate)
        {
            return ObservedSignal(replica.ReplicaId).Task;
        }
    }

    public PoolReplica Publish(PoolReplicaId? replicaId = null) => PublishIn(PoolIds.Default, replicaId);

    public PoolReplica PublishIn(string poolId, PoolReplicaId? replicaId = null)
    {
        var lost = new CancellationTokenSource();
        var replica = new PoolReplica(poolId, replicaId ?? PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), lost.Token);
        Observation[] seeing;
        TaskCompletionSource<PoolReplica>? waiters;
        lock (gate)
        {
            sources[replica.ReplicaId] = lost;
            current[poolId] = replica;
            waiters = published.GetValueOrDefault(poolId);
            published.Remove(poolId);
            seeing = [.. observers];
        }

        waiters?.TrySetResult(replica);
        foreach (var observation in seeing)
        {
            Notify(observation, replica);
        }

        return replica;
    }

    public async Task LoseAsync(PoolReplica replica)
    {
        CancellationTokenSource lost;
        lock (gate)
        {
            current.Remove(replica.PoolId);
            lost = sources[replica.ReplicaId];
        }

        await lost.CancelAsync();
    }

    public void Dispose()
    {
        foreach (var source in sources.Values)
        {
            source.Dispose();
        }
    }

    private void Notify(Observation observation, PoolReplica replica)
    {
        observation.Published(replica);
        lock (gate)
        {
            ObservedSignal(replica.ReplicaId).TrySetResult();
        }
    }

    private void Remove(Observation observation)
    {
        lock (gate)
        {
            observers.Remove(observation);
        }
    }

    private TaskCompletionSource<PoolReplica> WaiterOf(string poolId)
    {
        if (!published.TryGetValue(poolId, out var waiter))
        {
            published[poolId] = waiter = new TaskCompletionSource<PoolReplica>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return waiter;
    }

    private TaskCompletionSource ObservedSignal(PoolReplicaId replicaId)
    {
        if (!observed.TryGetValue(replicaId, out var signal))
        {
            observed[replicaId] = signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return signal;
    }
}
