using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class ControllableReplicas : IPoolReplicas, IDisposable
{
    private readonly Lock gate = new();
    private PoolReplica? current;
    private TaskCompletionSource<PoolReplica> published = NewWaiter();
    private readonly Dictionary<PoolReplicaId, CancellationTokenSource> sources = [];
    private readonly Dictionary<PoolReplicaId, TaskCompletionSource> served = [];

    public PoolReplica? TryGetLocal(string poolId)
    {
        lock (gate)
        {
            return current;
        }
    }

    public PoolReplica? Find(PoolReplicaId replicaId)
    {
        lock (gate)
        {
            return current is { } replica && replica.ReplicaId == replicaId ? replica : null;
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

    public async Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken)
    {
        Task<PoolReplica> waiting;
        lock (gate)
        {
            waiting = current is { } replica ? Task.FromResult(replica) : published.Task.WaitAsync(cancellationToken);
        }

        var served = await waiting;
        lock (gate)
        {
            Served(served.ReplicaId).TrySetResult();
        }

        return served;
    }

    public Task ServedAsync(PoolReplica replica)
    {
        lock (gate)
        {
            return Served(replica.ReplicaId).Task;
        }
    }

    public PoolReplica Publish(PoolReplicaId? replicaId = null)
    {
        var lost = new CancellationTokenSource();
        var replica = new PoolReplica(PoolIds.Default, replicaId ?? PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), lost.Token);
        lock (gate)
        {
            sources[replica.ReplicaId] = lost;
            current = replica;
            published.TrySetResult(replica);
        }

        return replica;
    }

    public async Task LoseAsync(PoolReplica replica)
    {
        CancellationTokenSource lost;
        lock (gate)
        {
            current = null;
            published = NewWaiter();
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

    private TaskCompletionSource Served(PoolReplicaId replicaId)
    {
        if (!served.TryGetValue(replicaId, out var signal))
        {
            served[replicaId] = signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return signal;
    }

    private static TaskCompletionSource<PoolReplica> NewWaiter() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
