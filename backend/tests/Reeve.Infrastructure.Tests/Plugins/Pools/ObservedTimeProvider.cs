using Microsoft.Extensions.Time.Testing;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class ObservedTimeProvider : FakeTimeProvider
{
    private readonly object gate = new();
    private readonly Dictionary<TimeSpan, int> created = [];
    private readonly List<(TimeSpan DueTime, int Count, TaskCompletionSource Signal)> waiters = [];

    public Task WaitForTimerAsync(TimeSpan dueTime, int count = 1)
    {
        lock (gate)
        {
            if (created.GetValueOrDefault(dueTime) >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((dueTime, count, signal));
            return signal.Task;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        lock (gate)
        {
            created[dueTime] = created.GetValueOrDefault(dueTime) + 1;
            foreach (var waiter in waiters.Where(waiter => waiter.DueTime == dueTime && created[dueTime] >= waiter.Count).ToList())
            {
                waiters.Remove(waiter);
                waiter.Signal.TrySetResult();
            }
        }

        return timer;
    }
}
