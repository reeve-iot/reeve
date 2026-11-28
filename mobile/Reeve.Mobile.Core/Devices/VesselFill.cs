namespace Reeve.Mobile.Core.Devices;

public enum VesselInkToken
{
    LiveInk,

    Txt,
}

public readonly record struct VesselInk(bool BaselineInsideFill, VesselInkToken Numeral, VesselInkToken Hint);

public static class VesselFill
{
    public static VesselInk Resolve(double fill, double baseline)
    {
        var clampedFill = Math.Clamp(fill, 0.0, 1.0);
        var clampedBaseline = Math.Clamp(baseline, 0.0, 1.0);

        var inside = clampedBaseline <= clampedFill;

        return inside
            ? new VesselInk(BaselineInsideFill: true, VesselInkToken.LiveInk, VesselInkToken.Txt)
            : new VesselInk(BaselineInsideFill: false, VesselInkToken.Txt, VesselInkToken.LiveInk);
    }

    public static double FractionForPan(double startFill, double totalY, double height)
    {
        var start = Math.Clamp(startFill, 0.0, 1.0);
        if (height <= 0)
        {
            return start;
        }

        return Math.Clamp(start - (totalY / height), 0.0, 1.0);
    }

    public static (double Top, double Height) SubmergedBand(double fill, double height)
    {
        var clampedFill = Math.Clamp(fill, 0.0, 1.0);
        var clampedHeight = Math.Max(0.0, height);
        var bandHeight = clampedHeight * clampedFill;
        return (clampedHeight - bandHeight, bandHeight);
    }
}
