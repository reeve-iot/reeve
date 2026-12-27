namespace Reeve.Mobile.Core.ViewModels.Controls;

public static class DialGeometry
{
    public const double StartAngle = 135d;

    public const double SweepAngle = 270d;

    public const double DefaultStep = 0.5d;

    private const double RingInner = 0.28d;

    private const double RingOuter = 0.55d;

    public static bool IsOnRing(double x, double y, double size)
    {
        var fromCentre = Math.Sqrt((x * x) + (y * y));
        return fromCentre >= size * RingInner && fromCentre <= size * RingOuter;
    }

    public static double AngleFor(double value, double min, double max)
        => StartAngle + (SweepAngle * Fraction(value, min, max));

    public static double Fraction(double value, double min, double max)
    {
        var span = max - min;
        return span <= 0 ? 0d : Math.Clamp((value - min) / span, 0d, 1d);
    }

    public static double ValueFor(double angleDegrees, double min, double max, double step = DefaultStep)
    {
        var span = max - min;
        if (span <= 0)
        {
            return min;
        }

        var angle = angleDegrees % 360d;
        if (angle < 0)
        {
            angle += 360d;
        }

        if (angle < StartAngle)
        {
            angle += 360d;
        }

        var offset = angle - StartAngle;
        if (offset > SweepAngle)
        {
            offset = offset - SweepAngle < (360d - SweepAngle) / 2d ? SweepAngle : 0d;
        }

        var raw = min + (span * offset / SweepAngle);
        return Snap(raw, min, max, step);
    }

    public static double Snap(double value, double min, double max, double step = DefaultStep)
    {
        if (step <= 0)
        {
            return Math.Clamp(value, min, max);
        }

        var steps = Math.Round((value - min) / step, MidpointRounding.AwayFromZero);
        return Math.Clamp(min + (steps * step), min, max);
    }
}
