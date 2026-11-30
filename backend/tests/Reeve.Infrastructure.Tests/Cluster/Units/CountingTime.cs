using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;

namespace Reeve.Infrastructure.Tests.Cluster.Units;

internal sealed class CountingTime : TimeProvider
{
    private readonly FakeTimeProvider clock = new();
    private int timers;
    private int fired;

    public int Timers => Volatile.Read(ref timers);

    public int Fired => Volatile.Read(ref fired);

    public void Advance(TimeSpan by) => clock.Advance(by);

    public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();

    public override long GetTimestamp() => clock.GetTimestamp();

    public override long TimestampFrequency => clock.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => clock.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = clock.CreateTimer(
            callbackState =>
            {
                Interlocked.Increment(ref fired);
                callback(callbackState);
            },
            state, dueTime, period);
        Interlocked.Increment(ref timers);
        return timer;
    }

    public static async Task UntilAsync(Func<bool> condition, string because)
    {
        try { await Reeve.Infrastructure.Tests.Plugins.Spin.UntilAsync(condition, TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { }
        condition().Should().BeTrue(because);
    }
}
