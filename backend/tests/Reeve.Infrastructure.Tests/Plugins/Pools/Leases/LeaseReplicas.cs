using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Leases;

internal sealed class LeaseReplicas(IPoolCaller caller) : IPoolReplicas, IDisposable
{
    private readonly Lock gate = new();
    private readonly CancellationTokenSource lost = new();
    private readonly List<(PoolReplicaId ReplicaId, string Reason)> abandoned = [];
    private readonly List<(TaskCompletionSource Signal, int Count)> waiting = [];
    private readonly List<(TaskCompletionSource Signal, int Count)> findWaiting = [];
    private int findCalls;
    private bool published = true;
    private bool unpublishAfterNextFind;

    private PoolReplica? replica;

    public PoolReplicaId ReplicaId { get; } = PoolReplicaId.New();

    private PoolReplica Current => replica ??= new PoolReplica(PoolIds.Default, ReplicaId, Environment.ProcessId, caller, lost.Token);

    public IReadOnlyList<(PoolReplicaId ReplicaId, string Reason)> Abandoned
    {
        get
        {
            lock (gate)
            {
                return [.. abandoned];
            }
        }
    }

    public CancellationToken ReplicaLost => lost.Token;

    public PoolReplica? TryGetLocal(string poolId) => Find(ReplicaId);

    public int FindCalls
    {
        get
        {
            lock (gate)
            {
                return findCalls;
            }
        }
    }

    public PoolReplica? Find(PoolReplicaId replicaId)
    {
        lock (gate)
        {
            findCalls++;
            foreach (var entry in findWaiting.Where(entry => findCalls >= entry.Count).ToList())
            {
                findWaiting.Remove(entry);
                entry.Signal.TrySetResult();
            }

            var found = published && replicaId == ReplicaId && !lost.IsCancellationRequested ? Current : null;
            if (found is not null && unpublishAfterNextFind)
            {
                unpublishAfterNextFind = false;
                published = false;
            }

            return found;
        }
    }

    public void UnpublishAfterNextFind()
    {
        lock (gate)
        {
            unpublishAfterNextFind = true;
        }
    }

    public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(Current);
        }
    }

    public void Abandon(PoolReplicaId replicaId, string reason)
    {
        lock (gate)
        {
            abandoned.Add((replicaId, reason));
            published = false;
            foreach (var entry in waiting.Where(entry => abandoned.Count >= entry.Count).ToList())
            {
                waiting.Remove(entry);
                entry.Signal.TrySetResult();
            }
        }
    }

    public Task WhenFoundAsync(int count)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (findCalls >= count)
            {
                return Task.CompletedTask;
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            findWaiting.Add((signal, count));
        }

        return signal.Task.WaitAsync(LeaseRig.Guard);
    }

    public Task WhenAbandonedAsync(int count = 1)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (abandoned.Count >= count)
            {
                return Task.CompletedTask;
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((signal, count));
        }

        return signal.Task.WaitAsync(LeaseRig.Guard);
    }

    public void Unpublish()
    {
        lock (gate)
        {
            published = false;
        }
    }

    public Task LoseAsync() => lost.CancelAsync();

    public void Dispose() => lost.Dispose();
}
