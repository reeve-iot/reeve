using Microsoft.Extensions.Time.Testing;

namespace Reeve.Infrastructure.Tests.Automations;

internal sealed class ParkingClock : TimeProvider
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _inner = new();
    private readonly object _gate = new();
    private int _parked;
    private TaskCompletionSource _nextPark = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

    public override long GetTimestamp() => _inner.GetTimestamp();

    public override long TimestampFrequency => _inner.TimestampFrequency;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = _inner.CreateTimer(callback, state, dueTime, period);
        lock (_gate)
        {
            _parked++;
            _nextPark.TrySetResult();
            _nextPark = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return timer;
    }

    public void Advance(TimeSpan by) => _inner.Advance(by);

    public Task UntilParkedAsync(int count) => ParkedAsync(count).WaitAsync(Patience);

    public async Task<TimeSpan> AdvanceUntilAsync(Task done, TimeSpan step)
    {
        var advanced = TimeSpan.Zero;
        int parked;
        lock (_gate) parked = _parked;
        while (!done.IsCompleted)
        {
            _inner.Advance(step);
            advanced += step;
            parked++;
            await Task.WhenAny(done, ParkedAsync(parked)).WaitAsync(Patience);
        }

        await done;
        return advanced;
    }

    private async Task ParkedAsync(int count)
    {
        while (true)
        {
            Task next;
            lock (_gate)
            {
                if (_parked >= count) return;
                next = _nextPark.Task;
            }

            await next;
        }
    }
}
