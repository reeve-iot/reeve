using Microsoft.Extensions.Logging;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Domain.Authorization;
using Reeve.Infrastructure.Authorization;

namespace Reeve.Infrastructure.Utility;

internal static class HomeZoneCalendar
{
    public static TimeZoneInfo Of(IFeatureConfig<HomeConfig> homeConfig, ILogger logger)
    {
        var timeZoneId = (homeConfig.TryGet() ?? throw new ConfigurationNotLoadedException(nameof(ConfigGroup.Home))).TimeZoneId;
        if (string.IsNullOrWhiteSpace(timeZoneId)) return TimeZoneInfo.Utc;

        var zone = AccessTimeWindows.FindHomeTimeZone(timeZoneId);
        if (zone is null) HouseholdTimeZone.ReportUnresolvableForUtility(timeZoneId, logger);
        return zone ?? TimeZoneInfo.Utc;
    }

    public static DateTime WallClock(DateTimeOffset at, TimeZoneInfo zone) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(at, zone).DateTime, DateTimeKind.Unspecified);

    public static DateTimeOffset AtWallClock(DateTime wallClock, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset).ToUniversalTime();
    }

    public static double LocalDays(DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone) =>
        (WallClock(to, zone) - WallClock(from, zone)).TotalDays;
}
