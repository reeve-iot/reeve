using Reeve.Infrastructure.Plugins.Pools;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class ObservedReplicas(IPoolPublications inner) : IPoolPublications
{
    private readonly TaskCompletionSource served = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IReadOnlyList<PoolReplica> Published => inner.Published;

    public Task FirstServedAsync(TimeSpan guard) => served.Task.WaitAsync(guard);

    public IDisposable Observe(Action<PoolReplica> published) =>
        inner.Observe(replica =>
        {
            published(replica);
            served.TrySetResult();
        });
}
