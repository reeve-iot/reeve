namespace Reeve.Infrastructure.Cameras.Motion;

internal readonly record struct CameraPtzMembers(
    double? Pan,
    double? Tilt,
    double? Zoom,
    string? PtzPreset,
    bool? PtzMoving);

internal static class CameraPtzSignal
{
    public const double PositionToleranceDegrees = 0.5;

    public const double ZoomTolerancePercent = 1;

    public static bool ShouldSignal(bool sourceDeclaresPtzMoving, bool oldHadState, CameraPtzMembers old, CameraPtzMembers updated)
    {
        if (sourceDeclaresPtzMoving)
        {
            return updated.PtzMoving switch
            {
                true => old.PtzMoving != true,
                false => old.PtzMoving == true,
                null => false,
            };
        }

        return MovedAround(old.Pan, updated.Pan, PositionToleranceDegrees)
            || Moved(old.Tilt, updated.Tilt, PositionToleranceDegrees)
            || Moved(old.Zoom, updated.Zoom, ZoomTolerancePercent)
            || (updated.PtzPreset is { } now && (old.PtzPreset is { } was ? !string.Equals(was, now, StringComparison.Ordinal) : oldHadState));
    }

    private static bool Moved(double? was, double? now, double tolerance) =>
        was is { } from && now is { } to && Math.Abs(to - from) > tolerance;

    private static bool MovedAround(double? was, double? now, double tolerance)
    {
        if (was is not { } from || now is not { } to) return false;
        var turn = Math.Abs(to - from) % 360;
        return Math.Min(turn, 360 - turn) > tolerance;
    }
}
