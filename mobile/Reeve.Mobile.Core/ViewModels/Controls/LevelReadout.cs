using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Core.ViewModels.Controls;

public static class LevelReadout
{
    private const double WholeNumberSpan = 50d;

    public static string Describe(double level, NumberControlRow? row)
    {
        if (row is null)
        {
            return string.Empty;
        }

        if (!row.HasReport && level <= 0)
        {
            return CanonicalValueFormatter.Missing;
        }

        var span = row.Maximum - row.Minimum;
        var value = row.Minimum + (Math.Clamp(level, 0, 1) * span);
        return CanonicalValueFormatter.Number(
            Math.Round(value, span >= WholeNumberSpan ? 0 : 1, MidpointRounding.AwayFromZero),
            row.Unit);
    }
}
