namespace Reeve.Infrastructure.Utility.Hours;

internal static class UtcHour
{
    public static readonly TimeSpan Length = TimeSpan.FromHours(1);

    public static DateTimeOffset StartOf(DateTimeOffset at)
    {
        var ticks = at.UtcTicks;
        return new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerHour, TimeSpan.Zero);
    }
}
