using System.Collections.Frozen;

namespace Reeve.Infrastructure.Automations;

public static class BuiltInTriggerTypes
{
    public const string StateChange = "StateChange";
    public const string DeviceEvent = "DeviceEvent";
    public const string GeofenceEnter = "GeofenceEnter";
    public const string GeofenceLeave = "GeofenceLeave";
    public const string Cron = "Cron";
    public const string Sun = "Sun";
    public const string Webhook = "Webhook";
    public const string CameraObjectDetected = "CameraObjectDetected";
    public const string CameraSoundDetected = "CameraSoundDetected";
    public const string CameraMotion = "CameraMotion";
    public const string CameraPlateRecognized = "CameraPlateRecognized";

    private static readonly FrozenSet<string> DeviceBound = new[]
    {
        StateChange, DeviceEvent, CameraObjectDetected, CameraPlateRecognized, CameraSoundDetected, CameraMotion,
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> All = DeviceBound
        .Concat([GeofenceEnter, GeofenceLeave, Cron, Sun, Webhook])
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool Exists(string triggerTypeId) => All.Contains(triggerTypeId);

    public static bool IsDeviceBound(string triggerTypeId) => DeviceBound.Contains(triggerTypeId);
}
