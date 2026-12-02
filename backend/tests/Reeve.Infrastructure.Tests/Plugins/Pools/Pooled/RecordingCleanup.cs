using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class RecordingCleanup(string name = "cleanup", List<string>? order = null, bool throws = false) : IPooledInstanceCleanup
{
    private readonly object gate = new();
    private readonly List<PooledBinding> calls = [];
    private TaskCompletionSource<int> reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int awaited = 1;

    public IReadOnlyList<PooledBinding> Calls
    {
        get
        {
            lock (gate)
            {
                return calls.ToList();
            }
        }
    }

    public Task WhenCalledAsync(int count, TimeSpan guard)
    {
        lock (gate)
        {
            awaited = count;
            reached = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (calls.Count >= count)
            {
                reached.TrySetResult(calls.Count);
            }

            return reached.Task.WaitAsync(guard);
        }
    }

    public void Unbound(PooledBinding binding)
    {
        lock (gate)
        {
            calls.Add(binding);
            order?.Add(name);
            if (calls.Count >= awaited)
            {
                reached.TrySetResult(calls.Count);
            }
        }

        if (throws)
        {
            throw new InvalidOperationException("cleanup failed for " + name);
        }
    }
}
