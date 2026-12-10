namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed class LogThrottle(TimeProvider timeProvider, TimeSpan period)
{
    private const long Never = long.MinValue;

    private long lastDue = Never;

    public bool Due()
    {
        while (true)
        {
            var last = Interlocked.Read(ref lastDue);
            var now = timeProvider.GetTimestamp();
            if (last != Never && timeProvider.GetElapsedTime(last, now) < period)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref lastDue, now, last) == last)
            {
                return true;
            }
        }
    }
}
