using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAuthoring.Units;

/// <summary>Maps a vendor value + its declared unit string to the canonical unit the outlet's
/// capability label promises (e.g. 5 kWh must surface as 5000 watt_hour, not 5, or the label lies). Unrecognised/absent unit passes through unchanged.</summary>
public static class PowerMetricConverters
{
    /// <summary>Converts a vendor power reading to watts using its declared unit: <c>kW</c> → ×1000,
    /// <c>mW</c> → ÷1000, <c>W</c> or unrecognised/blank → unchanged.</summary>
    public static double? PowerToWatts(double? value, string? vendorUnit)
    {
        if (value is not { } v)
        {
            return null;
        }

        return NormaliseUnit(vendorUnit) switch
        {
            "kw" => UnitConverters.KilowattsToWatts(v),
            "mw" => UnitConverters.MilliwattsToWatts(v),
            _ => v,
        };
    }

    /// <summary>Converts a vendor energy reading to watt-hours using its declared unit: <c>kWh</c> →
    /// ×1000, <c>MWh</c> → ×1e6, <c>mWh</c> → ÷1000, <c>Wh</c> or unrecognised/blank → unchanged.</summary>
    public static double? EnergyToWattHours(double? value, string? vendorUnit)
    {
        if (value is not { } v)
        {
            return null;
        }

        return NormaliseUnit(vendorUnit) switch
        {
            "kwh" => UnitConverters.KilowattHoursToWattHours(v),
            "mwh" when IsMegaWattHour(vendorUnit) => v * 1_000_000d,
            "mwh" => v / 1000d,
            _ => v,
        };
    }

    /// <summary>Converts a vendor voltage reading to volts using its declared unit (<c>mV</c> → ÷1000,
    /// <c>kV</c> → ×1000). Millivolts are the ORDINARY battery reading — assuming volts turns a 2.5V battery into 2500V.</summary>
    public static double? VoltageToVolts(double? value, string? vendorUnit)
    {
        if (value is not { } v)
        {
            return null;
        }

        return NormaliseUnit(vendorUnit) switch
        {
            "mv" => UnitConverters.MillivoltsToVolts(v),
            "kv" => UnitConverters.KilovoltsToVolts(v),
            _ => v,
        };
    }

    /// <summary>Converts a vendor current reading to amperes using its declared unit: <c>mA</c> →
    /// ÷1000, <c>A</c> or unrecognised/blank → unchanged.</summary>
    public static double? CurrentToAmperes(double? value, string? vendorUnit)
    {
        if (value is not { } v)
        {
            return null;
        }

        return NormaliseUnit(vendorUnit) switch
        {
            "ma" => UnitConverters.MilliamperesToAmperes(v),
            _ => v,
        };
    }

    private static string NormaliseUnit(string? unit) => unit?.Trim().ToLowerInvariant() ?? string.Empty;

    private static bool IsMegaWattHour(string? unit)
    {
        var trimmed = unit?.Trim();
        return trimmed is { Length: > 0 } && trimmed[0] == 'M';
    }
}
