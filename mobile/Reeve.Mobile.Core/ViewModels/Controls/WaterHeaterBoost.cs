using System.Globalization;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.ViewModels.Controls;

public static class WaterHeaterBoost
{
    public const string BoostKey = "waterheater.boost";

    public const string DurationKey = "waterheater.boostDuration";

    public static bool StartsBoost(DeviceCommandValue value) => value.Key == BoostKey && value.BoolValue == true;

    public static bool TryPair(
        DeviceCommandValue boostOn,
        string? enteredDuration,
        CapabilityAvailability? declaredDuration,
        out IReadOnlyList<DeviceCommandValue> values)
    {
        values = [];
        if (!TryParse(enteredDuration, out var seconds)
            || declaredDuration is null
            || seconds < (declaredDuration.Min ?? double.NegativeInfinity)
            || seconds > (declaredDuration.Max ?? double.PositiveInfinity))
        {
            return false;
        }

        values = [boostOn, DeviceCommandValue.Number(DurationKey, seconds)];
        return true;
    }

    private static bool TryParse(string? text, out double seconds) =>
        (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out seconds)
            || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
        && double.IsFinite(seconds);
}
