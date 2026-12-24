namespace Reeve.PluginHost.Grains.Supervision;

public static class StartBackoff
{
    public static readonly TimeSpan Cap = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan ForgivenAfter = TimeSpan.FromMinutes(5);

    public static TimeSpan DelayAfter(int failedAttempts, TimeSpan unit)
    {
        var intervals = Math.Pow(2, Math.Clamp(failedAttempts - 1, 0, 20)) - 1;
        return TimeSpan.FromTicks((long)Math.Min(unit.Ticks * intervals, Cap.Ticks));
    }
}
