using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed partial class PoolReplicaDirectory(ILogger<PoolReplicaDirectory> logger, TimeProvider timeProvider) : IPoolReplicas, IPoolPublications, IPoolPresence
{
    private readonly DateTimeOffset createdAt = timeProvider.GetUtcNow();

    private sealed class PoolState
    {
        internal PoolPublication? Current { get; set; }

        internal bool Retired { get; set; }

        internal bool EverPublished { get; set; }

        internal DateTimeOffset LastEnded { get; set; }

        internal TaskCompletionSource<PoolReplica> Waiter { get; set; } = NewWaiter();
    }

    private sealed class Observation(PoolReplicaDirectory directory, Action<PoolReplica> published) : IDisposable
    {
        internal Action<PoolReplica> Published { get; } = published;

        public void Dispose() => directory.Remove(this);
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, PoolState> pools = new(StringComparer.Ordinal);
    private readonly List<Observation> observers = [];

    public IReadOnlyList<PoolReplica> Published
    {
        get
        {
            lock (gate)
            {
                return LiveReplicas();
            }
        }
    }

    public PoolReplica? TryGetLocal(string poolId)
    {
        lock (gate)
        {
            return pools.TryGetValue(poolId, out var state) ? Live(state)?.Replica : null;
        }
    }

    public PoolReplica? Find(PoolReplicaId replicaId)
    {
        lock (gate)
        {
            foreach (var state in pools.Values)
            {
                if (Live(state) is { } publication && publication.Replica.ReplicaId == replicaId)
                {
                    return publication.Replica;
                }
            }

            return null;
        }
    }

    public PoolPresence Of(string poolId)
    {
        lock (gate)
        {
            if (!pools.TryGetValue(poolId, out var state) || !state.EverPublished)
            {
                return new PoolPresence(null, createdAt, false);
            }

            return Live(state) is { } publication
                ? new PoolPresence(publication.Replica, publication.PublishedAt, true)
                : new PoolPresence(null, state.Current is null ? state.LastEnded : timeProvider.GetUtcNow(), true);
        }
    }

    public IReadOnlyList<PoolPresence> Live()
    {
        lock (gate)
        {
            var live = new List<PoolPresence>();
            foreach (var state in pools.Values)
            {
                if (Live(state) is { } publication)
                {
                    live.Add(new PoolPresence(publication.Replica, publication.PublishedAt, true));
                }
            }

            return live;
        }
    }

    public Task<PoolReplica> WaitForLocalAsync(string poolId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var state = StateOf(poolId);
            if (Live(state) is { } publication)
            {
                return Task.FromResult(publication.Replica);
            }

            return state.Retired
                ? Task.FromCanceled<PoolReplica>(new CancellationToken(true))
                : state.Waiter.Task.WaitAsync(cancellationToken);
        }
    }

    public void Abandon(PoolReplicaId replicaId, string reason)
    {
        PoolPublication? target = null;
        lock (gate)
        {
            foreach (var state in pools.Values)
            {
                if (Live(state) is { } publication && publication.Replica.ReplicaId == replicaId)
                {
                    target = publication;
                    break;
                }
            }
        }

        if (target is null)
        {
            return;
        }

        lock (target.Exclusion)
        {
            Action<string>? callback;
            lock (gate)
            {
                if (pools.TryGetValue(target.Replica.PoolId, out var state) && ReferenceEquals(Live(state), target))
                {
                    callback = target.TakeAbandoned();
                    if (callback is not null)
                    {
                        state.Current = null;
                        state.LastEnded = timeProvider.GetUtcNow();
                    }
                }
                else
                {
                    callback = null;
                }
            }

            callback?.Invoke(reason);
        }
    }

    public PoolPublication Publish(PoolReplica replica, Action<string> abandoned, CancellationToken sessionEnded)
    {
        PoolPublication publication;
        TaskCompletionSource<PoolReplica> waiters;
        Observation[] seeing;
        lock (gate)
        {
            var state = StateOf(replica.PoolId);
            if (Live(state) is not null)
            {
                throw new InvalidOperationException($"The pool '{replica.PoolId}' already has a published replica.");
            }

            publication = new PoolPublication(this, replica, abandoned, timeProvider.GetUtcNow(), sessionEnded);
            state.Current = publication;
            state.EverPublished = true;
            waiters = state.Waiter;
            state.Waiter = NewWaiter();
            seeing = [.. observers];
        }

        waiters.TrySetResult(replica);
        foreach (var observation in seeing)
        {
            Notify(observation, replica);
        }

        return publication;
    }

    public void Retire(string poolId)
    {
        TaskCompletionSource<PoolReplica> waiters;
        lock (gate)
        {
            var state = StateOf(poolId);
            state.Retired = true;
            waiters = state.Waiter;
            state.Waiter = NewWaiter();
        }

        waiters.TrySetCanceled();
    }

    public IDisposable Observe(Action<PoolReplica> published)
    {
        var observation = new Observation(this, published);
        IReadOnlyList<PoolReplica> now;
        lock (gate)
        {
            observers.Add(observation);
            now = LiveReplicas();
        }

        foreach (var replica in now)
        {
            Notify(observation, replica);
        }

        return observation;
    }

    internal void Unpublish(PoolPublication publication)
    {
        lock (gate)
        {
            publication.TakeAbandoned();
            if (pools.TryGetValue(publication.Replica.PoolId, out var state) && ReferenceEquals(state.Current, publication))
            {
                state.Current = null;
                state.LastEnded = timeProvider.GetUtcNow();
            }
        }
    }

    private static TaskCompletionSource<PoolReplica> NewWaiter() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static PoolPublication? Live(PoolState state) =>
        state.Current is { } publication && !publication.SessionEnded.IsCancellationRequested ? publication : null;

    private PoolState StateOf(string poolId)
    {
        if (!pools.TryGetValue(poolId, out var state))
        {
            state = new PoolState();
            pools.Add(poolId, state);
        }

        return state;
    }

    private List<PoolReplica> LiveReplicas()
    {
        var replicas = new List<PoolReplica>();
        foreach (var state in pools.Values)
        {
            if (Live(state) is { } publication)
            {
                replicas.Add(publication.Replica);
            }
        }

        return replicas;
    }

    private void Remove(Observation observation)
    {
        lock (gate)
        {
            observers.Remove(observation);
        }
    }

    private void Notify(Observation observation, PoolReplica replica)
    {
        try
        {
            observation.Published(replica);
        }
        catch (Exception exception)
        {
            LogObserverFailed(logger, exception, replica.PoolId);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "An observer of the publication of pool {PoolId} failed.")]
    private static partial void LogObserverFailed(ILogger logger, Exception exception, string poolId);
}

internal sealed class PoolPublication : IDisposable
{
    private readonly PoolReplicaDirectory directory;
    private Action<string>? abandoned;

    internal PoolPublication(PoolReplicaDirectory directory, PoolReplica replica, Action<string> abandoned, DateTimeOffset publishedAt, CancellationToken sessionEnded)
    {
        PublishedAt = publishedAt;
        this.directory = directory;
        Replica = replica;
        SessionEnded = sessionEnded;
        this.abandoned = abandoned;
    }

    internal DateTimeOffset PublishedAt { get; }

    internal Lock Exclusion { get; } = new();

    internal PoolReplica Replica { get; }

    internal CancellationToken SessionEnded { get; }

    internal Action<string>? TakeAbandoned()
    {
        var taken = abandoned;
        abandoned = null;
        return taken;
    }

    public void Dispose()
    {
        lock (Exclusion)
        {
            directory.Unpublish(this);
        }
    }
}
