using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class CountingPublications(IPoolPublications inner) : IPoolPublications
{
    private readonly Lock gate = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
    private int seen;

    public IReadOnlyList<PoolReplica> Published => inner.Published;

    public IDisposable Observe(Action<PoolReplica> published) => inner.Observe(replica =>
    {
        published(replica);
        lock (gate)
        {
            seen++;
            foreach (var (count, signal) in waiting.Where(entry => seen >= entry.Count))
            {
                signal.TrySetResult();
            }
        }
    });

    public Task WhenSeenAsync(int count)
    {
        lock (gate)
        {
            if (seen >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
            return signal.Task;
        }
    }
}
