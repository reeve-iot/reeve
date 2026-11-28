using Reeve.Application.Utility;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility;

internal sealed class ScheduledCoefficientResolver : IScheduledCoefficientResolver
{
    public CoefficientResolutionResult Resolve(
        TariffVariable variable,
        IReadOnlyList<ScheduledCoefficientRule> rules,
        DateTimeOffset at,
        TimeZoneInfo homeZone)
    {
        var warnings = new List<string>();
        var matching = GetMatchingRules(rules, HomeZoneCalendar.WallClock(at, homeZone));

        if (matching.Count == 0)
        {
            if (variable.ConstantValue.HasValue)
                return new CoefficientResolutionResult(variable.ConstantValue.Value, warnings);

            throw new MissingScheduledCoefficientValueException(variable.Name);
        }

        var maxPriority = matching.Max(r => r.Priority);
        var topRules = matching.Where(r => r.Priority == maxPriority).ToList();

        if (topRules.Count > 1)
        {
            warnings.Add(
                $"Multiple scheduled coefficient rules with priority {maxPriority} match at {at:O} for variable '{variable.Name}'. " +
                "Using the first match. Consider resolving the overlap.");
        }

        return new CoefficientResolutionResult(topRules[0].Value, warnings);
    }

    public IReadOnlyList<DateTimeOffset> SplitIntoBuckets(
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyList<ScheduledCoefficientRule> rules,
        TimeZoneInfo homeZone,
        CancellationToken ct)
    {
        if (from >= to)
            return [from];

        var boundaries = new SortedSet<DateTimeOffset> { from, to };
        var lastDay = HomeZoneCalendar.WallClock(to, homeZone).Date;

        for (var day = HomeZoneCalendar.WallClock(from, homeZone).Date; day <= lastDay; day = day.AddDays(1))
        {
            ct.ThrowIfCancellationRequested();
            var midnight = HomeZoneCalendar.AtWallClock(day, homeZone);
            if (midnight > from && midnight < to)
                boundaries.Add(midnight);

            foreach (var rule in rules)
            {
                var startBoundary = HomeZoneCalendar.AtWallClock(day + rule.StartTime.ToTimeSpan(), homeZone);
                if (startBoundary > from && startBoundary < to)
                    boundaries.Add(startBoundary);

                var endBoundary = HomeZoneCalendar.AtWallClock(day + rule.EndTime.ToTimeSpan(), homeZone);
                if (endBoundary > from && endBoundary < to)
                    boundaries.Add(endBoundary);
            }
        }

        return boundaries.ToList();
    }

    private static List<ScheduledCoefficientRule> GetMatchingRules(
        IReadOnlyList<ScheduledCoefficientRule> rules,
        DateTime at)
    {
        return rules
            .Where(r => IsDateInRange(r, at))
            .Where(r => IsDayOfWeekMatch(r, at))
            .Where(r => IsTimeInRange(r, at))
            .ToList();
    }

    private static bool IsDateInRange(ScheduledCoefficientRule rule, DateTime at)
    {
        var date = DateOnly.FromDateTime(at);
        if (rule.ValidFrom.HasValue && date < rule.ValidFrom.Value)
            return false;
        if (rule.ValidTo.HasValue && date > rule.ValidTo.Value)
            return false;
        return true;
    }

    private static bool IsDayOfWeekMatch(ScheduledCoefficientRule rule, DateTime at)
    {
        if (rule.DaysOfWeek == 0)
            return true;

        var dayBit = (byte)(1 << (int)at.DayOfWeek);
        return (rule.DaysOfWeek & dayBit) != 0;
    }

    private static bool IsTimeInRange(ScheduledCoefficientRule rule, DateTime at)
    {
        var time = TimeOnly.FromDateTime(at);
        var start = rule.StartTime;
        var end = rule.EndTime;

        if (start == end)
            return true;

        if (start < end)
            return time >= start && time < end;

        return time >= start || time < end;
    }
}
