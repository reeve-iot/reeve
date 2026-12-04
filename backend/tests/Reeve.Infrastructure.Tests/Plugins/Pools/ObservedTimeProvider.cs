using Microsoft.Extensions.Time.Testing;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class ObservedTimeProvider : FakeTimeProvider
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly object gate = new();
    private readonly Dictionary<TimeSpan, int> created = [];
    private readonly Dictionary<TimeSpan, DisposalHold> holds = [];
    private readonly List<(TimeSpan DueTime, int Count, TaskCompletionSource Signal)> waiters = [];

    public IDisposable HoldTimerDisposal(TimeSpan dueTime)
    {
        lock (gate)
        {
            var hold = new DisposalHold();
            holds[dueTime] = hold;
            return hold;
        }
    }

    public int CreatedCount(TimeSpan dueTime)
    {
        lock (gate)
        {
            return created.GetValueOrDefault(dueTime);
        }
    }

    public async Task WaitForTimerAsync(TimeSpan dueTime, int count = 1)
    {
        Task wait;
        lock (gate)
        {
            if (created.GetValueOrDefault(dueTime) >= count)
            {
                return;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((dueTime, count, signal));
            wait = signal.Task;
        }

        try
        {
            await wait.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"No timer with due time {dueTime} was created (waited for occurrence {count}) within {HangGuard.TotalSeconds:0} seconds.");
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

        lock (gate)
        {
            return holds.TryGetValue(dueTime, out var hold) ? new HeldTimer(timer, hold) : timer;
        }
    }

    private sealed class DisposalHold : IDisposable
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Released => released.Task;

        public void Dispose() => released.TrySetResult();
    }

    private sealed class HeldTimer(ITimer inner, DisposalHold hold) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

        public void Dispose() => inner.Dispose();

        public async ValueTask DisposeAsync()
        {
            await hold.Released.WaitAsync(HangGuard);
            await inner.DisposeAsync();
        }
    }
}
