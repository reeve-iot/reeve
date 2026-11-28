namespace Reeve.Infrastructure.Utility;

internal static class BillingPeriodCalculator
{
    internal static (DateTimeOffset From, DateTimeOffset To) GetCurrentBillingPeriod(int startDay, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = HomeZoneCalendar.WallClock(now, zone);
        var from = PeriodStart(local.Year, local.Month, startDay);
        if (local < from)
        {
            var previousMonth = local.AddMonths(-1);
            from = PeriodStart(previousMonth.Year, previousMonth.Month, startDay);
        }

        var nextMonth = from.AddMonths(1);
        var to = PeriodStart(nextMonth.Year, nextMonth.Month, startDay);

        return (HomeZoneCalendar.AtWallClock(from, zone), HomeZoneCalendar.AtWallClock(to, zone));
    }

    internal static (DateTimeOffset From, DateTimeOffset To) GetPreviousBillingPeriod(int startDay, DateTimeOffset now, TimeZoneInfo zone)
    {
        var (currentFrom, _) = GetCurrentBillingPeriod(startDay, now, zone);
        var previousMonth = HomeZoneCalendar.WallClock(currentFrom, zone).AddMonths(-1);
        var previousFrom = PeriodStart(previousMonth.Year, previousMonth.Month, startDay);

        return (HomeZoneCalendar.AtWallClock(previousFrom, zone), currentFrom);
    }

    internal static IEnumerable<BillingPeriodSlice> Slices(int startDay, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone)
    {
        for (var current = from; current < to;)
        {
            var (periodFrom, periodTo) = GetCurrentBillingPeriod(startDay, current, zone);
            var end = periodTo < to ? periodTo : to;
            yield return new BillingPeriodSlice(periodFrom, periodTo,
                HomeZoneCalendar.LocalDays(current, end, zone) / HomeZoneCalendar.LocalDays(periodFrom, periodTo, zone));
            current = end;
        }
    }

    private static DateTime PeriodStart(int year, int month, int startDay) =>
        new(year, month, Math.Min(startDay, DateTime.DaysInMonth(year, month)), 0, 0, 0, DateTimeKind.Unspecified);
}

internal readonly record struct BillingPeriodSlice(DateTimeOffset PeriodFrom, DateTimeOffset PeriodTo, double Share);
