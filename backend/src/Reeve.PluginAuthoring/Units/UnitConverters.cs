using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAuthoring.Units;

/// <summary>Pure vendor-unit → canonical-unit numeric converters. A convenience, not a trust/enforcement
/// boundary — each function documents its <see cref="CanonicalUnits"/> target and rounding rule.</summary>
public static class UnitConverters
{
    /// <summary>The default upper bound of the Zigbee/ZCL brightness scale (0–254).</summary>
    public const int DefaultVendorBrightnessMax = 254;

    /// <summary>Converts vendor mireds to canonical kelvin (rounded). <c>kelvin = 1e6 / mired</c>
    /// (e.g. 250 mired = 4000 K). Throws if <paramref name="mireds"/> is not positive.</summary>
    public static int MiredsToKelvin(double mireds)
    {
        if (mireds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(mireds), mireds, "Mireds must be positive.");
        }

        return (int)Math.Round(1_000_000d / mireds, MidpointRounding.AwayFromZero);
    }

    /// <summary>The inverse of <see cref="MiredsToKelvin"/> (<c>mired = 1e6 / kelvin</c>). Throws if
    /// <paramref name="kelvin"/> is not positive.</summary>
    public static int KelvinToMireds(double kelvin)
    {
        if (kelvin <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(kelvin), kelvin, "Kelvin must be positive.");
        }

        return (int)Math.Round(1_000_000d / kelvin, MidpointRounding.AwayFromZero);
    }

    /// <summary>Converts vendor brightness (0..<paramref name="vendorMax"/>, default 254) to canonical percent
    /// 0–100, rounded and clamped. Throws if <paramref name="vendorMax"/> is not positive.</summary>
    public static int VendorBrightnessToPercent(double vendorBrightness, int vendorMax = DefaultVendorBrightnessMax)
    {
        if (vendorMax <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(vendorMax), vendorMax, "Vendor brightness max must be positive.");
        }

        var percent = (int)Math.Round(vendorBrightness / vendorMax * 100d, MidpointRounding.AwayFromZero);
        return ClampInt(percent, 0, 100);
    }

    /// <summary>The inverse of <see cref="VendorBrightnessToPercent"/>: percent 0–100 to vendor
    /// 0..<paramref name="vendorMax"/>, rounded and clamped. Throws if vendorMax is not positive.</summary>
    public static int PercentToVendorBrightness(double percent, int vendorMax = DefaultVendorBrightnessMax)
    {
        if (vendorMax <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(vendorMax), vendorMax, "Vendor brightness max must be positive.");
        }

        var clampedPercent = Math.Clamp(percent, 0d, 100d);
        var vendor = (int)Math.Round(clampedPercent / 100d * vendorMax, MidpointRounding.AwayFromZero);
        return ClampInt(vendor, 0, vendorMax);
    }

    /// <summary>Converts vendor °F to canonical °C, exact (no rounding — round at the display edge if needed).
    /// <c>°C = (°F − 32) × 5 / 9</c> (32 = 0, 212 = 100).</summary>
    public static double FahrenheitToCelsius(double fahrenheit) => (fahrenheit - 32d) * 5d / 9d;

    /// <summary>The inverse of <see cref="FahrenheitToCelsius"/>: <c>°F = °C × 9 / 5 + 32</c>.</summary>
    public static double CelsiusToFahrenheit(double celsius) => celsius * 9d / 5d + 32d;

    /// <summary>Converts vendor kWh to canonical watt-hours (× 1000, exact). Without this a vendor 5 kWh
    /// would surface mislabeled as "5 Wh".</summary>
    public static double KilowattHoursToWattHours(double kilowattHours) => kilowattHours * 1000d;

    /// <summary>The inverse of <see cref="KilowattHoursToWattHours"/> (÷ 1000).</summary>
    public static double WattHoursToKilowattHours(double wattHours) => wattHours / 1000d;

    /// <summary>Converts vendor kW to canonical watts (× 1000, exact). E.g. 1.5 kW = 1500 W.</summary>
    public static double KilowattsToWatts(double kilowatts) => kilowatts * 1000d;

    /// <summary>The inverse of <see cref="KilowattsToWatts"/> (÷ 1000).</summary>
    public static double WattsToKilowatts(double watts) => watts / 1000d;

    /// <summary>Converts vendor mW to canonical watts (÷ 1000, exact). E.g. 250 mW = 0.25 W.</summary>
    public static double MilliwattsToWatts(double milliwatts) => milliwatts / 1000d;

    /// <summary>The inverse of <see cref="MilliwattsToWatts"/> (× 1000).</summary>
    public static double WattsToMilliwatts(double watts) => watts * 1000d;

    /// <summary>Converts vendor mV to canonical volts (÷ 1000, exact). The battery case: Z2M/HA report a
    /// coin cell in millivolts, which unconverted reads as an absurd "2500 V".</summary>
    public static double MillivoltsToVolts(double millivolts) => millivolts / 1000d;

    /// <summary>The inverse of <see cref="MillivoltsToVolts"/> (× 1000).</summary>
    public static double VoltsToMillivolts(double volts) => volts * 1000d;

    /// <summary>Converts vendor kV to canonical volts (× 1000, exact). E.g. 0.23 kV = 230 V.</summary>
    public static double KilovoltsToVolts(double kilovolts) => kilovolts * 1000d;

    /// <summary>Converts vendor mA to canonical amperes (÷ 1000, exact). E.g. 430 mA = 0.43 A.</summary>
    public static double MilliamperesToAmperes(double milliamperes) => milliamperes / 1000d;

    /// <summary>The inverse of <see cref="MilliamperesToAmperes"/> (× 1000).</summary>
    public static double AmperesToMilliamperes(double amperes) => amperes * 1000d;

    /// <summary>Clamps to the inclusive [min, max] range; never converts units. Throws
    /// <see cref="ArgumentException"/> when <paramref name="min"/> &gt; <paramref name="max"/>.</summary>
    public static double Clamp(double value, double min, double max)
    {
        if (min > max)
        {
            throw new ArgumentException($"min ({min}) must not exceed max ({max}).", nameof(min));
        }

        return Math.Clamp(value, min, max);
    }

    /// <summary>The integer counterpart to <see cref="Clamp"/>. Throws <see cref="ArgumentException"/>
    /// when <paramref name="min"/> &gt; <paramref name="max"/>.</summary>
    public static int ClampInt(int value, int min, int max)
    {
        if (min > max)
        {
            throw new ArgumentException($"min ({min}) must not exceed max ({max}).", nameof(min));
        }

        return Math.Clamp(value, min, max);
    }
}
