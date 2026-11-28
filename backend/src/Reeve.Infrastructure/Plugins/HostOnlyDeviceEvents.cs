using Reeve.Contracts;

namespace Reeve.Infrastructure.Plugins;

internal static class HostOnlyDeviceEvents
{
    public static bool IsHostOnly(string eventType) =>
        eventType is DeviceEventTypeTokens.CameraMotionStarted or DeviceEventTypeTokens.CameraMotionStopped;
}
