namespace Reeve.Mobile.Core.Devices;

public static class CameraPictureLayout
{
    private const double Widescreen = 9d / 16d;

    public const double Breathing = 8;

    public static double PictureHeight(double width, double visibleHeight, bool fullScreen)
        => fullScreen ? visibleHeight : Math.Max(0, Math.Min(width * Widescreen, visibleHeight - Breathing));
}
