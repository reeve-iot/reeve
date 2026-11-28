using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Household.Reconciling;

namespace Reeve.Infrastructure.Automations.Seams;

internal static class ReeveHomeTimeZone
{
    public static async Task<TimeZoneInfo> ResolveAsync(HomeConfigProvider homes, ILogger logger, CancellationToken cancellationToken)
    {
        await homes.Installed.WaitAsync(cancellationToken);
        return Resolve(homes, logger);
    }

    public static TimeZoneInfo Resolve(HomeConfigProvider homes, ILogger logger)
    {
        var timeZoneId = homes.Current?.TimeZoneId;
        if (string.IsNullOrWhiteSpace(timeZoneId))
            return TimeZoneInfo.Utc;

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            logger.LogWarning(ex,
                "Workflow engine could not resolve home time zone '{TimeZoneId}'; defaulting to UTC for ${{now.local*}}.",
                timeZoneId);
            return TimeZoneInfo.Utc;
        }
    }
}
