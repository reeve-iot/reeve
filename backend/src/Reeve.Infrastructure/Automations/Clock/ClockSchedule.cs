using System.Globalization;
using Cronos;
using Reeve.Infrastructure.Automations.Triggers;

namespace Reeve.Infrastructure.Automations.Clock;

internal sealed record HomeClock(TimeZoneInfo Zone, double? Latitude, double? Longitude);

internal abstract class ClockSchedule
{
    public abstract DateTimeOffset? NextAfter(DateTimeOffset after, HomeClock home);

    public virtual bool WaitsForLocation(HomeClock home) => false;

    public static bool IsScheduled(string triggerTypeId) =>
        triggerTypeId.Equals(BuiltInTriggerTypes.Cron, StringComparison.OrdinalIgnoreCase)
        || triggerTypeId.Equals(BuiltInTriggerTypes.Sun, StringComparison.OrdinalIgnoreCase);

    public static ClockSchedule Parse(string triggerTypeId, IReadOnlyDictionary<string, string> config)
    {
        if (triggerTypeId.Equals(BuiltInTriggerTypes.Sun, StringComparison.OrdinalIgnoreCase))
        {
            var atSunset = string.Equals(config.GetValueOrDefault("event"), "Sunset", StringComparison.OrdinalIgnoreCase);
            return new SunSchedule(atSunset, OffsetMinutesOf(config));
        }

        return new CronSchedule(CronExpression.Parse(
            config.GetValueOrDefault("cronExpression") ?? throw new FormatException("the cron expression is missing")));
    }

    internal static int OffsetMinutesOf(IReadOnlyDictionary<string, string> config) =>
        int.TryParse(config.GetValueOrDefault("offsetMinutes"), NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite
            | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out var offset) ? offset : 0;

    private sealed class CronSchedule(CronExpression expression) : ClockSchedule
    {
        public override DateTimeOffset? NextAfter(DateTimeOffset after, HomeClock home) =>
            expression.GetNextOccurrence(after, home.Zone)?.ToUniversalTime();
    }

    private sealed class SunSchedule(bool atSunset, int offsetMinutes) : ClockSchedule
    {
        public override bool WaitsForLocation(HomeClock home) => home.Latitude is null || home.Longitude is null;

        public override DateTimeOffset? NextAfter(DateTimeOffset after, HomeClock home)
        {
            if (home.Latitude is not { } latitude || home.Longitude is not { } longitude)
            {
                return null;
            }

            var dayOfEvent = new DateTimeOffset(after.AddMinutes(-offsetMinutes).UtcDateTime.Date, TimeSpan.Zero);
            return Enumerable.Range(-1, 4)
                .Select(day => EventOn(dayOfEvent.AddDays(day), latitude, longitude))
                .Where(occurrence => occurrence > after)
                .Min();
        }

        private DateTimeOffset? EventOn(DateTimeOffset day, double latitude, double longitude)
        {
            var (sunrise, sunset) = SunCalculator.Calculate(day.AddHours(12), latitude, longitude);
            var occurrence = atSunset ? sunset : sunrise;
            return occurrence == DateTimeOffset.MaxValue || occurrence == DateTimeOffset.MinValue
                ? null
                : WholeSecond(occurrence.AddMinutes(offsetMinutes));
        }

        private static DateTimeOffset WholeSecond(DateTimeOffset time) =>
            new(time.UtcTicks - time.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }
}
