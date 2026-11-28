namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

internal sealed class StepClock : TimeProvider
{
    private sealed class Entry(StepClock owner, TimerCallback callback, object? state, DateTimeOffset due) : ITimer
    {
        public DateTimeOffset Due { get; } = due;
        public bool Live { get; set; } = true;

        public bool Change(TimeSpan dueTime, TimeSpan period) => false;

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner.gate)
            {
                Live = false;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private readonly object gate = new();
    private readonly List<Entry> timers = [];
    private DateTimeOffset now = new(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (gate)
        {
            return now;
        }
    }

    public override long GetTimestamp() => GetUtcNow().Ticks;

    public int Waiting
    {
        get
        {
            lock (gate)
            {
                return timers.Count(timer => timer.Live);
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (gate)
        {
            var entry = new Entry(this, callback, state, now + dueTime);
            timers.Add(entry);
            return entry;
        }
    }

    public void Advance(TimeSpan by)
    {
        List<Entry> due;
        lock (gate)
        {
            now += by;
            due = [.. timers.Where(timer => timer.Live && timer.Due <= now).OrderBy(timer => timer.Due)];
            foreach (var timer in due)
            {
                timer.Live = false;
            }
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    public async Task<T> DriveAsync<T>(Task<T> work, TimeSpan step)
    {
        while (!work.IsCompleted)
        {
            if (Waiting >= 2)
            {
                Advance(step);
            }
            else
            {
                await Task.Yield();
            }
        }

        return await work;
    }
}
