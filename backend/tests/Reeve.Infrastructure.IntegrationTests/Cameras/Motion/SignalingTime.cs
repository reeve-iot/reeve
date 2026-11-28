using Microsoft.Extensions.Time.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Cameras.Motion;

internal sealed class SignalingTime(DateTimeOffset start) : FakeTimeProvider(start)
{
    private int created;

    public int TimersCreated => Volatile.Read(ref created);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        Interlocked.Increment(ref created);
        return timer;
    }
}
