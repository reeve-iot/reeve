using Microsoft.Extensions.Time.Testing;

namespace Reeve.PluginHost.Tests;

internal sealed class ObservedTimeProvider : FakeTimeProvider
{
    private readonly object gate = new();
    private readonly List<TimeSpan> created = [];
    private readonly List<(TimeSpan Due, TaskCompletionSource Signal)> waiting = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> countWaiting = [];

    public int TimersCreated
    {
        get
        {
            lock (gate)
            {
                return created.Count;
            }
        }
    }

    public Task WhenTimersCreated(int count)
    {
        lock (gate)
        {
            if (created.Count >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            countWaiting.Add((count, signal));
            return signal.Task;
        }
    }

    public Task WhenTimerCreated(TimeSpan dueTime)
    {
        lock (gate)
        {
            if (created.Contains(dueTime))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((dueTime, signal));
            return signal.Task;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        lock (gate)
        {
            created.Add(dueTime);
            foreach (var entry in countWaiting.Where(entry => created.Count >= entry.Count))
            {
                entry.Signal.TrySetResult();
            }

            foreach (var entry in waiting.Where(entry => entry.Due == dueTime))
            {
                entry.Signal.TrySetResult();
            }
        }

        return timer;
    }
}
