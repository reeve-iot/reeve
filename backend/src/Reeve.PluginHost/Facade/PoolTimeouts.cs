namespace Reeve.PluginHost.Facade;

internal static class PoolTimeouts
{
    public static long ToMilliseconds(TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        var milliseconds = Math.Ceiling(timeout.TotalMilliseconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(milliseconds, int.MaxValue, nameof(timeout));
        return (long)milliseconds;
    }

    public static long ToCatchUpMilliseconds(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero)
        {
            return 0;
        }

        return (long)Math.Min(Math.Ceiling(timeout.TotalMilliseconds), int.MaxValue);
    }
}
