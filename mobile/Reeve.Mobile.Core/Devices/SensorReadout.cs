using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Core.Devices;

public sealed record SensorReadoutCell(string Value, string Label);

public sealed record SensorReadout(
    string HeroValue,
    string HeroUnit,
    SoilMoistureLevel? HeroMoisture,
    IReadOnlyList<SensorReadoutCell> Cells,
    IReadOnlyList<string> Meta)
{
    public static readonly SensorReadout Empty =
        new(CanonicalValueFormatter.Missing, string.Empty, null, Array.Empty<SensorReadoutCell>(), Array.Empty<string>());
}

public static class SensorReadoutProjection
{
    public static SensorReadout From(IEnumerable<ReadingControlRow> rows, ViewMode mode = ViewMode.Basic)
    {
        var sorted = SortByImportance(rows.Where(row => !IsVoltage(row)));
        if (sorted.Count == 0)
        {
            return SensorReadout.Empty;
        }

        var measurements = sorted.Where(row => !IsDiagnostic(row)).ToList();
        var diagnostics = sorted.Where(IsDiagnostic).ToList();
        if (measurements.Count == 0)
        {
            var lead = diagnostics.FirstOrDefault(row => mode == ViewMode.Advanced || IsBattery(row));
            if (lead is null)
            {
                return SensorReadout.Empty;
            }

            measurements.Add(lead);
            diagnostics.Remove(lead);
        }

        var hero = measurements[0];
        var heroUnit = CanonicalValueFormatter.Unit(hero.Unit);

        return new SensorReadout(
            StripUnitSuffix(hero.ValueDisplay, heroUnit),
            heroUnit,
            MoistureOf(hero),
            measurements.Skip(1).Select(row => new SensorReadoutCell(row.ValueDisplay, row.Label)).ToArray(),
            diagnostics
                .Where(row => mode == ViewMode.Advanced || IsBattery(row))
                .Where(row => row.ValueDisplay != CanonicalValueFormatter.Missing)
                .Select(row => (IsBattery(row) ? "Battery" : row.Label) + " " + row.ValueDisplay)
                .ToArray());
    }

    private static bool IsDiagnostic(ReadingControlRow row) => SensorReadingPriority.RankOf(row.Key) >= 900;

    private static bool IsBattery(ReadingControlRow row) =>
        SensorReadingPriority.RankOf(row.Key) == 900 && row.Key.Contains("battery", StringComparison.OrdinalIgnoreCase);

    private static List<ReadingControlRow> SortByImportance(IEnumerable<ReadingControlRow> rows) =>
        rows.OrderBy(row => SensorReadingPriority.RankOf(row.Key)).ToList();

    private static SoilMoistureLevel? MoistureOf(ReadingControlRow hero) =>
        SoilMoisture.IsSoilMoisture(hero.Key) && TryReadPercent(hero.ValueDisplay) is double percent
            ? SoilMoisture.Classify(percent)
            : null;

    private static double? TryReadPercent(string valueDisplay)
    {
        var numeric = valueDisplay.AsSpan().TrimEnd();
        var end = numeric.Length;
        while (end > 0 && !char.IsAsciiDigit(numeric[end - 1]))
        {
            end--;
        }

        return double.TryParse(
            numeric[..end],
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,
            out var value)
            ? value
            : null;
    }

    private static bool IsVoltage(ReadingControlRow row) =>
        string.Equals(row.Unit, "volt", StringComparison.OrdinalIgnoreCase) ||
        row.Key.Contains("voltage", StringComparison.OrdinalIgnoreCase) ||
        row.Label.Contains("voltage", StringComparison.OrdinalIgnoreCase);

    private static string StripUnitSuffix(string valueDisplay, string suffix) =>
        suffix.Length == 0 || !valueDisplay.EndsWith(suffix, StringComparison.Ordinal)
            ? valueDisplay
            : valueDisplay[..^suffix.Length].TrimEnd();
}
