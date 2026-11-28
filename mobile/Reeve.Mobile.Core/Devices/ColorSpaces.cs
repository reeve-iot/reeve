namespace Reeve.Mobile.Core.Devices;

public static class ColorSpaces
{
    public static (byte Red, byte Green, byte Blue) HsToRgb(double hueDeg, double saturationPct)
    {
        var h = ((hueDeg % 360d) + 360d) % 360d;
        var s = Math.Clamp(saturationPct / 100d, 0d, 1d);
        var c = s;
        var x = c * (1d - Math.Abs(((h / 60d) % 2d) - 1d));
        var m = 1d - c;

        double r1, g1, b1;
        if (h < 60) { r1 = c; g1 = x; b1 = 0; }
        else if (h < 120) { r1 = x; g1 = c; b1 = 0; }
        else if (h < 180) { r1 = 0; g1 = c; b1 = x; }
        else if (h < 240) { r1 = 0; g1 = x; b1 = c; }
        else if (h < 300) { r1 = x; g1 = 0; b1 = c; }
        else { r1 = c; g1 = 0; b1 = x; }

        return (Channel(r1 + m), Channel(g1 + m), Channel(b1 + m));
    }

    public static (double Hue, double Saturation) RgbToHs(byte red, byte green, byte blue)
    {
        var r = red / 255d;
        var g = green / 255d;
        var b = blue / 255d;

        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;

        double hue;
        if (delta == 0) hue = 0;
        else if (max == r) hue = 60d * (((g - b) / delta) % 6d);
        else if (max == g) hue = 60d * (((b - r) / delta) + 2d);
        else hue = 60d * (((r - g) / delta) + 4d);

        return (
            Math.Round(((hue % 360d) + 360d) % 360d),
            Math.Round(max == 0 ? 0d : (delta / max) * 100d));
    }

    private static byte Channel(double unit) =>
        (byte)Math.Clamp(Math.Round(unit * 255d, MidpointRounding.AwayFromZero), 0d, 255d);
}
