using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Utility;

internal static class UtilityPropertyClassifier
{
    private static readonly string[] AllUtilityTypes = Enum.GetNames<UtilityType>();

    private static readonly string[] ElectricityAndHeat = [nameof(UtilityType.Electricity), nameof(UtilityType.Heat)];

    private static readonly string[] VolumeTypes =
        [nameof(UtilityType.Water), nameof(UtilityType.Gas), nameof(UtilityType.Sewage)];

    private static readonly HashSet<string> EnergyUnits = Set(
        "wh", "watt_hour", "watthour", "kwh", "kilowatt_hour", "kilowatthour", "mwh", "megawatt_hour");

    private static readonly HashSet<string> PowerUnits = Set("w", "watt", "kw", "kilowatt");

    private static readonly HashSet<string> VolumeUnits = Set(
        "l", "liter", "litre", "liters", "litres", "m3", "m^3", "cubic_meter", "cubicmeter", "cubic_metre");

    private static readonly HashSet<string> HeatEnergyUnits = Set("gj", "gigajoule", "mj", "megajoule");

    private static readonly HashSet<string> NonUtilityUnits = Set(
        "percent", "%", "celsius", "°c", "c", "fahrenheit", "°f", "kelvin", "k",
        "volt", "v", "mv", "millivolt", "ampere", "a", "ma", "milliampere",
        "lux", "lx", "hectopascal", "hpa", "pascal", "pa", "bar", "psi",
        "ppm", "ppb", "microgram_per_cubic_meter", "ug/m3", "µg/m³",
        "degree", "°", "lqi", "rssi", "dbm", "decibel", "db",
        "minute", "min", "day", "second", "s", "hour", "h", "ms",
        "count", "index", "hz", "hertz", "rpm", "ph", "us/cm");

    private static readonly string[] AntiHints =
    [
        "leak", "detect", "alarm", "concentration", "factor", "quality", "battery", "link", "signal", "fault",
        "test", "heater",
    ];

    private static readonly string[] GenericMeterHints =
        ["meter", "consum", "usage", "volume", "counter", "total", "reading"];

    public static ClassifiedMeterProperty Classify(string capabilityKey, string? unit)
    {
        var key = (capabilityKey ?? string.Empty).Trim().ToLowerInvariant();
        var normalizedUnit = (unit ?? string.Empty).Trim().ToLowerInvariant()
            .Replace("³", "3", StringComparison.Ordinal);

        if (normalizedUnit.Length > 0)
        {
            var byUnit = ClassifyByUnit(normalizedUnit);
            if (byUnit is not null)
                return byUnit;
        }

        if (AntiHints.Any(hint => key.Contains(hint, StringComparison.Ordinal)))
            return ClassifiedMeterProperty.None;

        var byKeyword = ClassifyByKeyword(key);
        if (byKeyword is not null)
            return byKeyword;

        if (normalizedUnit.Length == 0 && GenericMeterHints.Any(hint => key.Contains(hint, StringComparison.Ordinal)))
            return new ClassifiedMeterProperty(AllUtilityTypes, SuggestedMeasurementKind: null);

        return ClassifiedMeterProperty.None;
    }

    private static ClassifiedMeterProperty? ClassifyByUnit(string normalizedUnit)
    {
        if (EnergyUnits.Contains(normalizedUnit))
            return new ClassifiedMeterProperty(ElectricityAndHeat, nameof(MeasurementKind.CumulativeCounter));

        if (PowerUnits.Contains(normalizedUnit))
            return new ClassifiedMeterProperty(ElectricityAndHeat, nameof(MeasurementKind.InstantaneousPower));

        if (VolumeUnits.Contains(normalizedUnit))
            return new ClassifiedMeterProperty(VolumeTypes, nameof(MeasurementKind.CumulativeCounter));

        if (HeatEnergyUnits.Contains(normalizedUnit))
            return new ClassifiedMeterProperty([nameof(UtilityType.Heat)], nameof(MeasurementKind.CumulativeCounter));

        if (NonUtilityUnits.Contains(normalizedUnit))
            return ClassifiedMeterProperty.None;

        return null;
    }

    private static ClassifiedMeterProperty? ClassifyByKeyword(string key)
    {
        if (key.Contains("sewage", StringComparison.Ordinal) || key.Contains("wastewater", StringComparison.Ordinal))
            return new ClassifiedMeterProperty([nameof(UtilityType.Sewage)], nameof(MeasurementKind.CumulativeCounter));

        if (key.Contains("water", StringComparison.Ordinal))
            return new ClassifiedMeterProperty([nameof(UtilityType.Water)], nameof(MeasurementKind.CumulativeCounter));

        if (key.Contains("gas", StringComparison.Ordinal))
            return new ClassifiedMeterProperty([nameof(UtilityType.Gas)], nameof(MeasurementKind.CumulativeCounter));

        if (key.Contains("heat", StringComparison.Ordinal))
            return new ClassifiedMeterProperty([nameof(UtilityType.Heat)], nameof(MeasurementKind.CumulativeCounter));

        if (key.Contains("energy", StringComparison.Ordinal)
            || key.Contains("electric", StringComparison.Ordinal)
            || key.Contains("kwh", StringComparison.Ordinal))
        {
            return new ClassifiedMeterProperty(ElectricityAndHeat, nameof(MeasurementKind.CumulativeCounter));
        }

        if (key.Contains("power", StringComparison.Ordinal))
            return new ClassifiedMeterProperty(ElectricityAndHeat, nameof(MeasurementKind.InstantaneousPower));

        return null;
    }

    private static HashSet<string> Set(params string[] values) =>
        new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
}

internal sealed record ClassifiedMeterProperty(
    IReadOnlyList<string> MatchingUtilityTypes,
    string? SuggestedMeasurementKind)
{
    public static readonly ClassifiedMeterProperty None = new([], null);
}
