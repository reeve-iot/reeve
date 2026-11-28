using Microsoft.Extensions.Time.Testing;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

internal sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;

    public override DateTimeOffset GetUtcNow() => UtcNow;
}

internal sealed class CountingFakeTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
{
    private int created;
    private int fires;

    public int TimersCreated => Volatile.Read(ref created);

    public int TimerFires => Volatile.Read(ref fires);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(
            timerState =>
            {
                Interlocked.Increment(ref fires);
                callback(timerState);
            },
            state, dueTime, period);
        Interlocked.Increment(ref created);
        return timer;
    }
}
