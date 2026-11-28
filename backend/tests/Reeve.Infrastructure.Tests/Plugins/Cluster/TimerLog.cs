using Microsoft.Extensions.Time.Testing;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster;

internal sealed class TimerLog : FakeTimeProvider
{
    private readonly object _gate = new();
    private readonly List<TimeSpan> _dues = [];
    private readonly List<(TimeSpan Due, TaskCompletionSource Source)> _waiters = [];
    private readonly List<(TimeSpan Due, TrackedTimer Timer)> _created = [];

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new TrackedTimer(base.CreateTimer(callback, state, dueTime, period));
        lock (_gate)
        {
            _created.Add((dueTime, timer));
            var index = _waiters.FindIndex(w => w.Due == dueTime);
            if (index < 0)
            {
                _dues.Add(dueTime);
            }
            else
            {
                _waiters[index].Source.TrySetResult();
                _waiters.RemoveAt(index);
            }
        }

        return timer;
    }

    public Task TimerWithDue(TimeSpan due)
    {
        lock (_gate)
        {
            if (_dues.Remove(due))
                return Task.CompletedTask;

            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((due, source));
            return source.Task;
        }
    }

    public int LiveTimersWithDue(TimeSpan due)
    {
        lock (_gate)
            return _created.Count(c => c.Due == due && !c.Timer.IsDisposed);
    }

    private sealed class TrackedTimer(ITimer inner) : ITimer
    {
        private int _disposed;

        public bool IsDisposed => Volatile.Read(ref _disposed) == 1;

        public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

        public void Dispose()
        {
            Volatile.Write(ref _disposed, 1);
            inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Volatile.Write(ref _disposed, 1);
            return inner.DisposeAsync();
        }
    }
}
