namespace Reeve.Infrastructure.Automations.Blocks;

internal static class ColorSpaces
{
    public static (byte Red, byte Green, byte Blue) HsToRgb(double hue, double saturation)
    {
        var chroma = Math.Clamp(saturation / 100d, 0d, 1d);
        var sector = hue / 60d;
        var second = chroma * (1d - Math.Abs((sector % 2d) - 1d));
        var (red, green, blue) = (int)sector switch
        {
            0 => (chroma, second, 0d),
            1 => (second, chroma, 0d),
            2 => (0d, chroma, second),
            3 => (0d, second, chroma),
            4 => (second, 0d, chroma),
            _ => (chroma, 0d, second),
        };
        var lift = 1d - chroma;
        return (Channel(red + lift), Channel(green + lift), Channel(blue + lift));
    }

    public static (double Hue, double Saturation) RgbToHs(byte red, byte green, byte blue)
    {
        var max = Math.Max(red, Math.Max(green, blue));
        var delta = max - Math.Min(red, Math.Min(green, blue));
        if (delta == 0)
            return (0d, 0d);

        var sector = max == red ? (green - blue) / (double)delta
            : max == green ? ((blue - red) / (double)delta) + 2d
            : ((red - green) / (double)delta) + 4d;
        return (Wrap(60d * sector), delta * 100d / max);
    }

    public static double Wrap(double hue)
    {
        var turned = ((hue % 360d) + 360d) % 360d;
        return turned < 360d ? turned : 0d;
    }

    private static byte Channel(double value) => (byte)Math.Round(value * 255d, MidpointRounding.AwayFromZero);
}
