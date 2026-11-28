namespace Reeve.Infrastructure.Workloads.PluginRoll;

public sealed class PluginRollTurnsInFlight
{
    private readonly object _gate = new();
    private int _count;
    private TaskCompletionSource _empty = Completed();

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public Task WhenEmpty
    {
        get
        {
            lock (_gate)
            {
                return _empty.Task;
            }
        }
    }

    public IDisposable Enter()
    {
        lock (_gate)
        {
            if (_count++ == 0)
            {
                _empty = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        return new Entry(this);
    }

    private void Leave()
    {
        TaskCompletionSource? emptied = null;
        lock (_gate)
        {
            if (--_count == 0)
            {
                emptied = _empty;
            }
        }

        emptied?.TrySetResult();
    }

    private static TaskCompletionSource Completed()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        done.SetResult();
        return done;
    }

    private sealed class Entry(PluginRollTurnsInFlight owner) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                owner.Leave();
            }
        }
    }
}
