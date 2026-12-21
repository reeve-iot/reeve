using System.Globalization;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.ViewModels.Controls;

public static class WaterHeaterBoost
{
    public const string BoostKey = "waterheater.boost";

    public const string DurationKey = "waterheater.boostDuration";

    public const string DurationLabel = "Boost duration (minutes)";

    private const double CatalogueMinSeconds = 1;

    private const double CatalogueMaxSeconds = 4294967295;

    private const decimal SecondsPerMinute = 60;

    public static bool StartsBoost(DeviceCommandValue value) => value.Key == BoostKey && value.BoolValue == true;

    public static (double Min, double Max) RangeSeconds(CapabilityAvailability? declared) =>
        (Math.Max(declared?.Min ?? CatalogueMinSeconds, CatalogueMinSeconds),
            Math.Min(declared?.Max ?? CatalogueMaxSeconds, CatalogueMaxSeconds));

    public static string RangeHint(CapabilityAvailability? declared)
    {
        var (min, max) = RangeSeconds(declared);
        return $"Whole seconds, between {Minutes(min)} and {Minutes(max)} minutes";
    }

    public static bool TryPair(
        DeviceCommandValue boostOn,
        string? enteredMinutes,
        CapabilityAvailability? declaredDuration,
        out IReadOnlyList<DeviceCommandValue> values)
    {
        values = [];
        if (declaredDuration is null || !TryParseSeconds(enteredMinutes, out var seconds))
        {
            return false;
        }

        var (min, max) = RangeSeconds(declaredDuration);
        if (seconds < min || seconds > max)
        {
            return false;
        }

        values = [boostOn, DeviceCommandValue.Number(DurationKey, seconds)];
        return true;
    }

    private static string Minutes(double seconds) =>
        (seconds / (double)SecondsPerMinute).ToString("0.##", CultureInfo.CurrentCulture);

    private static bool TryParseSeconds(string? minutes, out double seconds)
    {
        seconds = 0;
        if (!(decimal.TryParse(minutes, NumberStyles.Float, CultureInfo.CurrentCulture, out var parsed)
                || decimal.TryParse(minutes, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)))
        {
            return false;
        }

        var total = parsed * SecondsPerMinute;
        if (total != decimal.Truncate(total))
        {
            return false;
        }

        seconds = (double)total;
        return true;
    }
}
