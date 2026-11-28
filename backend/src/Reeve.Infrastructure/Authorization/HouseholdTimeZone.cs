using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Authorization;

namespace Reeve.Infrastructure.Authorization;

public static class HouseholdTimeZone
{
    private static readonly long ReportIntervalMilliseconds = (long)TimeSpan.FromMinutes(15).TotalMilliseconds;
    private static readonly ConcurrentDictionary<string, long> LastReported = new(StringComparer.Ordinal);

    public static HomeLocalMoment? LocalMomentAt(DateTimeOffset utcNow, string? timeZoneId, ILogger logger)
    {
        var moment = AccessTimeWindows.HomeLocalMomentAt(utcNow, timeZoneId);
        if (moment is null)
        {
            ReportUnresolvable(timeZoneId, logger);
        }

        return moment;
    }

    public static void ReportUnresolvable(string? timeZoneId, ILogger logger)
    {
        if (FirstReportInInterval("auth", timeZoneId))
        {
            logger.LogError(
                "auth.time_window.zone_unresolved: the household time zone '{TimeZoneId}' cannot be resolved on this host, so every time-windowed grant is denied. Repeats of this error for the same zone are suppressed for 15 minutes.",
                timeZoneId);
        }
    }

    public static void ReportUnresolvableForUtility(string? timeZoneId, ILogger logger)
    {
        if (FirstReportInInterval("utility", timeZoneId))
        {
            logger.LogError(
                "utility.time_zone_unresolved: the household time zone '{TimeZoneId}' cannot be resolved on this host, so utility buckets, billing periods and time-of-use rules are evaluated in UTC. Repeats of this error for the same zone are suppressed for 15 minutes.",
                timeZoneId);
        }
    }

    private static bool FirstReportInInterval(string area, string? timeZoneId)
    {
        var key = $"{area}:{timeZoneId}";
        var now = Environment.TickCount64;
        if (LastReported.TryGetValue(key, out var last) && now - last < ReportIntervalMilliseconds)
        {
            return false;
        }

        LastReported[key] = now;
        return true;
    }
}
