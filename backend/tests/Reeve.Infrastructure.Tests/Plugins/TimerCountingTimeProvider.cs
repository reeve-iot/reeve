using Microsoft.Extensions.Time.Testing;

namespace Reeve.Infrastructure.Tests.Plugins;

internal sealed class TimerCountingTimeProvider : FakeTimeProvider
{
    private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(30);
    private readonly object _gate = new();
    private readonly List<(int Count, TaskCompletionSource Reached)> _waiters = [];
    private int _created;
    private int _fired;

    public TimerCountingTimeProvider()
    {
    }

    public TimerCountingTimeProvider(DateTimeOffset start) : base(start)
    {
    }

    public int TimersCreated
    {
        get { lock (_gate) return _created; }
    }

    public int TimersFired => Volatile.Read(ref _fired);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(
            callbackState =>
            {
                Interlocked.Increment(ref _fired);
                callback(callbackState);
            },
            state, dueTime, period);
        List<TaskCompletionSource> reached = [];
        lock (_gate)
        {
            _created++;
            _waiters.RemoveAll(waiter =>
            {
                if (waiter.Count > _created) return false;
                reached.Add(waiter.Reached);
                return true;
            });
        }

        foreach (var waiter in reached) waiter.TrySetResult();
        return timer;
    }

    public Task WaitForTimersAsync(int count)
    {
        lock (_gate)
        {
            if (_created >= count) return Task.CompletedTask;
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, reached));
            return reached.Task.WaitAsync(WaitBound);
        }
    }

    public async Task AdvanceOnceCreatedAsync(int count, TimeSpan by)
    {
        await WaitForTimersAsync(count);
        Advance(by);
    }
}
