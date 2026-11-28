using System.Globalization;
using Microsoft.Maui.Graphics;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Converters;

public sealed class ToneColorConverter : IValueConverter, IMultiValueConverter
{
    private const float ChipTint = 0.20f;
    private const float TileTint = 0.28f;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Shape(Resolve(value is TileTone tone ? tone : TileTone.None, parameter as string), targetType);

    public object Convert(object?[]? values, Type targetType, object? parameter, CultureInfo culture)
    {
        var on = values is { Length: > 0 } && values[0] is true;
        var tone = values is { Length: > 1 } && values[1] is TileTone t ? t : TileTone.None;
        return Shape(Resolve(on ? tone : TileTone.None, parameter as string), targetType);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static object Shape(Color color, Type targetType) =>
        targetType == typeof(Brush) ? new SolidColorBrush(color) : color;

    private static Color Resolve(TileTone tone, string? role)
    {
        if (tone == TileTone.None)
        {
            return role switch
            {
                "Chip" or "Tile" => TileTokens.Color("Sur2"),
                "Solid" => TileTokens.Color("Sur"),
                _ => TileTokens.Color("Mut"),
            };
        }

        var token = tone.ToString();
        return role switch
        {
            "Chip" => TileTokens.Color(token).WithAlpha(ChipTint),
            "Tile" => TileTokens.Color(token).WithAlpha(TileTint),
            "Ink" => TileTokens.Color(token + "Ink"),
            "Text" => TileTokens.Color(token + "Text"),
            _ => TileTokens.Color(token),
        };
    }
}
