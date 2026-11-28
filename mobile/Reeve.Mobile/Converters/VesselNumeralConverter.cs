using System.Globalization;
using Microsoft.Maui.Graphics;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Converters;

public sealed class VesselNumeralConverter : IMultiValueConverter
{
    public object Convert(object?[]? values, Type targetType, object? parameter, CultureInfo culture)
    {
        var fill = ReadDouble(values, 0, 0.0);
        var baseline = ReadDouble(values, 1, 0.5);

        var ink = VesselFill.Resolve(fill, baseline);
        var wantsHint = parameter is string s && s.Equals("hint", StringComparison.OrdinalIgnoreCase);
        var token = wantsHint ? ink.Hint : ink.Numeral;

        return TileTokens.Color(token == VesselInkToken.LiveInk ? "LiveInk" : "Txt");
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static double ReadDouble(object?[]? values, int index, double fallback)
    {
        if (values is null || index >= values.Length)
        {
            return fallback;
        }

        return values[index] switch
        {
            double d => d,
            float f => f,
            int i => i,
            IConvertible c => SafeToDouble(c, fallback),
            _ => fallback,
        };
    }

    private static double SafeToDouble(IConvertible convertible, double fallback)
    {
        try
        {
            return convertible.ToDouble(CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return fallback;
        }
    }
}
