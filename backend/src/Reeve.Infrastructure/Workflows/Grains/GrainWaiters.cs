namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class GrainWaiters<TKey, TAnswer>
    where TKey : notnull
{
    private readonly Dictionary<TKey, List<TaskCompletionSource<TAnswer>>> waiting = [];

    public bool IsEmpty => waiting.Count == 0;

    public IReadOnlyList<TKey> Keys => [.. waiting.Keys];

    public async Task<TAnswer> WaitAsync(TKey key, Func<Task> look, CancellationToken cancellationToken)
    {
        var waiter = new TaskCompletionSource<TAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!waiting.TryGetValue(key, out var waiters))
        {
            waiters = [];
            waiting.Add(key, waiters);
        }

        waiters.Add(waiter);
        try
        {
            await look();
            return await waiter.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            Remove(key, waiter);
        }
    }

    public void Answer(TKey key, TAnswer answer)
    {
        if (waiting.Remove(key, out var waiters))
        {
            foreach (var waiter in waiters)
            {
                waiter.TrySetResult(answer);
            }
        }
    }

    public void Fail(TKey key, Exception fault)
    {
        if (waiting.Remove(key, out var waiters))
        {
            foreach (var waiter in waiters)
            {
                waiter.TrySetException(fault);
            }
        }
    }

    private void Remove(TKey key, TaskCompletionSource<TAnswer> waiter)
    {
        if (waiting.TryGetValue(key, out var waiters) && waiters.Remove(waiter) && waiters.Count == 0)
        {
            waiting.Remove(key);
        }
    }
}
