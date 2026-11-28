namespace Reeve.Mobile.Core.ViewModels.Controls;

public static class ColorSurfaceGeometry
{
    public static (double Hue, double Saturation) HueSaturationAt(double x, double y, double width, double height)
    {
        if (width <= 0 || height <= 0)
        {
            return (0d, 0d);
        }

        var hue = Math.Clamp(x / width, 0d, 1d) * 360d;
        var saturation = (1d - Math.Clamp(y / height, 0d, 1d)) * 100d;
        return (hue, saturation);
    }

    public static (double X, double Y) PositionFor(double hue, double saturation, double width, double height)
    {
        if (width <= 0 || height <= 0)
        {
            return (0d, 0d);
        }

        var x = Math.Clamp(hue / 360d, 0d, 1d) * width;
        var y = (1d - Math.Clamp(saturation / 100d, 0d, 1d)) * height;
        return (x, y);
    }
}
