using Reeve.Contracts;

namespace Reeve.Infrastructure.Cameras.Motion;

internal enum MotionStretchMode
{
    Counted,
    Masked,
}

internal enum HeartbeatDecision
{
    Drop,
    StartCounted,
    StartMasked,
    ExtendCounted,
    ExtendMasked,
}

internal readonly record struct PtzQuietWindow(DateTimeOffset From, DateTimeOffset Until)
{
    public bool Contains(DateTimeOffset instant) => From <= instant && instant < Until;
}

internal static class MotionGateDecision
{
    public static DateTimeOffset ObservedAt(DateTimeOffset? reportedAt, DateTimeOffset arrival) =>
        reportedAt is { } reported && reported < arrival ? reported : arrival;

    public static bool IsCameraType(string? deviceType) =>
        string.Equals(deviceType, DeviceTypes.Camera, StringComparison.OrdinalIgnoreCase);

    public static HeartbeatDecision Decide(
        bool isCamera,
        DateTimeOffset? reportedAt,
        DateTimeOffset arrival,
        PtzQuietWindow? window,
        MotionStretchMode? existing)
    {
        if (!isCamera || (reportedAt is { } reported && arrival - reported > CameraMotionReporting.Hold))
        {
            return HeartbeatDecision.Drop;
        }

        if (existing is { } mode)
        {
            return mode == MotionStretchMode.Counted ? HeartbeatDecision.ExtendCounted : HeartbeatDecision.ExtendMasked;
        }

        var observed = ObservedAt(reportedAt, arrival);
        return window is { } quiet && quiet.Contains(observed)
            ? HeartbeatDecision.StartMasked
            : HeartbeatDecision.StartCounted;
    }
}
