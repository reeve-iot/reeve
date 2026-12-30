namespace Reeve.Infrastructure.Automations.Clock;

internal sealed record SchedulePage(DateTimeOffset? Due, DateTimeOffset? Missed, DateTimeOffset? Next)
{
    public static SchedulePage Empty { get; } = new(null, null, null);

    public static SchedulePage WaitingForLocation { get; } = Empty with { WaitsForLocation = true };

    public bool WaitsForLocation { get; private init; }

    public bool MovesMark => WaitsForLocation || Due is not null || Missed is not null;
}

internal static class ScheduleBook
{
    public static readonly TimeSpan Lateness = TimeSpan.FromMinutes(10);

    public static DateTimeOffset StartPoint(DateTimeOffset? mark, DateTimeOffset createdAtUtc, DateTimeOffset automationUpdatedAtUtc)
    {
        var handledUpTo = mark ?? createdAtUtc;
        return handledUpTo > automationUpdatedAtUtc ? handledUpTo : automationUpdatedAtUtc;
    }

    public static SchedulePage Open(ClockSchedule schedule, DateTimeOffset startPoint, DateTimeOffset now, HomeClock home)
    {
        if (schedule.WaitsForLocation(home))
        {
            return SchedulePage.WaitingForLocation;
        }

        var next = schedule.NextAfter(now, home);
        if (startPoint >= now)
        {
            return new SchedulePage(null, null, next);
        }

        var due = NewestBetween(schedule, Later(startPoint, now - Lateness - TimeSpan.FromTicks(1)), now, home);
        if (due is not null)
        {
            return new SchedulePage(due, null, next);
        }

        var missed = schedule.NextAfter(startPoint, home);
        return new SchedulePage(null, missed <= now ? missed : null, next);
    }

    private static DateTimeOffset? NewestBetween(ClockSchedule schedule, DateTimeOffset after, DateTimeOffset until, HomeClock home)
    {
        DateTimeOffset? newest = null;
        for (var occurrence = schedule.NextAfter(after, home); occurrence <= until; occurrence = schedule.NextAfter(occurrence.Value, home))
        {
            newest = occurrence;
        }

        return newest;
    }

    private static DateTimeOffset Later(DateTimeOffset left, DateTimeOffset right) => left > right ? left : right;
}
