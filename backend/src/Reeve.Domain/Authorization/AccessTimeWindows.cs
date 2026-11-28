using System.Linq.Expressions;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Authorization;

public sealed record HomeLocalMoment(DayOfWeek Day, TimeOnly Time)
{
    public DayOfWeek PreviousDay => (DayOfWeek)(((int)Day + 6) % 7);

    public static HomeLocalMoment At(DateTime local) => new(local.DayOfWeek, TimeOnly.FromDateTime(local));
}

public static class AccessTimeWindows
{
    private static readonly Expression<Func<DayOfWeek, TimeOnly, TimeOnly, HomeLocalMoment, bool>> Opens =
        (day, start, end, now) =>
            (day == now.Day && start <= end && now.Time >= start && now.Time < end) ||
            (day == now.Day && start > end && now.Time >= start) ||
            (day == now.PreviousDay && start > end && now.Time < end);

    private static readonly Func<DayOfWeek, TimeOnly, TimeOnly, HomeLocalMoment, bool> OpensNow = Opens.Compile();

    public static TimeZoneInfo? FindHomeTimeZone(string? homeTimeZoneId)
    {
        if (string.IsNullOrWhiteSpace(homeTimeZoneId))
        {
            return null;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(homeTimeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    public static HomeLocalMoment? HomeLocalMomentAt(DateTimeOffset utcNow, string? homeTimeZoneId)
    {
        var zone = FindHomeTimeZone(homeTimeZoneId);
        return zone is null ? null : HomeLocalMoment.At(TimeZoneInfo.ConvertTime(utcNow, zone).DateTime);
    }

    public static bool IsOpen(DayOfWeek day, TimeOnly start, TimeOnly end, HomeLocalMoment now) => OpensNow(day, start, end, now);

    public static DateTimeOffset? ClosesAt(
        IReadOnlyCollection<(DayOfWeek DayOfWeek, TimeOnly StartTime, TimeOnly EndTime)> windows,
        DateTimeOffset utcNow,
        string? homeTimeZoneId)
    {
        var zone = FindHomeTimeZone(homeTimeZoneId);
        if (zone is null || windows.Count == 0)
        {
            return null;
        }

        var local = TimeZoneInfo.ConvertTime(utcNow, zone).DateTime;
        DateTime? closes = null;
        for (var step = 0; step <= windows.Count && LatestEndOpenAt(windows, local) is { } end && end > local; step++)
        {
            closes = end;
            local = end;
        }

        return closes is { } at ? new DateTimeOffset(at, zone.GetUtcOffset(at)) : null;
    }

    private static DateTime? LatestEndOpenAt(
        IEnumerable<(DayOfWeek DayOfWeek, TimeOnly StartTime, TimeOnly EndTime)> windows, DateTime local)
    {
        var now = HomeLocalMoment.At(local);
        DateTime? latest = null;
        foreach (var (day, start, end) in windows.Where(window => IsOpen(window.DayOfWeek, window.StartTime, window.EndTime, now)))
        {
            var endDate = start > end && day == now.Day ? local.Date.AddDays(1) : local.Date;
            var closes = endDate.Add(end.ToTimeSpan());
            if (latest is null || closes > latest)
            {
                latest = closes;
            }
        }

        return latest;
    }

    public static Expression<Func<DeviceAccessTimeWindow, bool>> OpenDeviceWindows(HomeLocalMoment? now) =>
        Bind<DeviceAccessTimeWindow>(now, window => window.DayOfWeek, window => window.StartTime, window => window.EndTime);

    public static Expression<Func<SceneAccessTimeWindow, bool>> OpenSceneWindows(HomeLocalMoment? now) =>
        Bind<SceneAccessTimeWindow>(now, window => window.DayOfWeek, window => window.StartTime, window => window.EndTime);

    private static Expression<Func<TWindow, bool>> Bind<TWindow>(
        HomeLocalMoment? now,
        Expression<Func<TWindow, DayOfWeek>> day,
        Expression<Func<TWindow, TimeOnly>> start,
        Expression<Func<TWindow, TimeOnly>> end)
    {
        if (now is null)
        {
            return _ => false;
        }

        var window = Expression.Parameter(typeof(TWindow), "window");
        var body = new ParameterSubstitution(new Dictionary<ParameterExpression, Expression>
        {
            [Opens.Parameters[0]] = new ParameterSubstitution(day.Parameters[0], window).Visit(day.Body),
            [Opens.Parameters[1]] = new ParameterSubstitution(start.Parameters[0], window).Visit(start.Body),
            [Opens.Parameters[2]] = new ParameterSubstitution(end.Parameters[0], window).Visit(end.Body),
            [Opens.Parameters[3]] = Expression.Constant(now),
        }).Visit(Opens.Body);
        return Expression.Lambda<Func<TWindow, bool>>(body, window);
    }

    private sealed class ParameterSubstitution(IReadOnlyDictionary<ParameterExpression, Expression> replacements) : ExpressionVisitor
    {
        public ParameterSubstitution(ParameterExpression parameter, Expression replacement)
            : this(new Dictionary<ParameterExpression, Expression> { [parameter] = replacement })
        {
        }

        protected override Expression VisitParameter(ParameterExpression node) =>
            replacements.TryGetValue(node, out var replacement) ? replacement : node;
    }
}
