using System.Globalization;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.ViewModels.Controls;

public sealed record LevelStop(double Fraction, string Label)
{
    private static readonly double[] DimmerFractions = [0.01, 0.25, 0.40, 0.70, 1.0];

    public static IReadOnlyList<LevelStop> For(NumberControlRow? row)
    {
        if (row is null)
        {
            return Dimmer();
        }

        var span = row.Maximum - row.Minimum;
        if (span <= 0)
        {
            return Dimmer();
        }

        if (string.IsNullOrWhiteSpace(row.Unit) || row.Unit == "percent")
        {
            return Dimmer();
        }

        var stops = new List<LevelStop>(5);
        var seen = new HashSet<double>();
        for (var i = 0; i < 5; i++)
        {
            var raw = row.Minimum + (span * i / 4d);
            var rounded = Math.Round(raw, MidpointRounding.AwayFromZero);
            var clamped = Math.Clamp(rounded, row.Minimum, row.Maximum);

            if (!seen.Add(clamped))
            {
                continue;
            }

            stops.Add(new LevelStop((clamped - row.Minimum) / span, CanonicalValueFormatter.Number(clamped, row.Unit)));
        }

        return stops.Count > 0 ? stops : Dimmer();
    }

    private static IReadOnlyList<LevelStop> Dimmer() =>
        DimmerFractions
            .Select(fraction => new LevelStop(fraction, fraction.ToString("P0", CultureInfo.CurrentCulture)))
            .ToArray();
}
