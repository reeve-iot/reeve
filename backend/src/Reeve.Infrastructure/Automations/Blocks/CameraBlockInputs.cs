using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Infrastructure.Automations.Blocks;

internal static class CameraBlockInputs
{
    public static bool TryResolveDeviceId(
        IReadOnlyDictionary<string, object?> inputs, out Guid deviceId, out string? error)
    {
        deviceId = Guid.Empty;
        error = null;

        if (!inputs.TryGetValue("Device", out var deviceObject))
        {
            error = "Input 'Device' is required.";
            return false;
        }

        if (DevicePortInputs.TryReadId(deviceObject, out deviceId))
        {
            return true;
        }

        error = DevicePortInputs.Refusal("Device");
        return false;
    }

    public static bool TryResolveEventId(
        IReadOnlyDictionary<string, object?> inputs, out string eventId, out string? error)
    {
        eventId = string.Empty;
        error = null;

        if (!inputs.TryGetValue("EventId", out var eventObject) || eventObject is not string candidate)
        {
            error = "Input 'EventId' is required and must be a string.";
            return false;
        }

        if (!CameraEventId.IsValid(candidate))
        {
            error = "Input 'EventId' is not in the accepted character set (A-Z a-z 0-9 . _ -), is empty, "
                + $"is only dots, or is longer than {CameraEventId.MaxLength} characters.";
            return false;
        }

        eventId = candidate;
        return true;
    }
}
