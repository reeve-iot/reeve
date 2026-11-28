using Reeve.Infrastructure.Automations.Blocks;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal readonly record struct ScannedWorkflowBlock(string DevicePort, bool IsWrite, bool IsTarget = false);

internal static class ScannedWorkflowBlocks
{
    public const string KeyPort = "CanonicalCapabilityKey";

    private static readonly Dictionary<string, ScannedWorkflowBlock> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SetProperty"] = new(PropertyBlockTargets.TargetInput, true, true),
        ["GetProperty"] = new(PropertyBlockTargets.TargetInput, false, true),
        ["WaitForProperty"] = new(PropertyBlockTargets.TargetInput, false, true),
        ["SetDeviceState"] = new("DeviceId", true),
        ["GetDeviceBoolProperty"] = new("Device", false),
        ["GetDeviceStringProperty"] = new("Device", false),
        ["GetDeviceIntProperty"] = new("Device", false),
        ["GetDeviceNumberProperty"] = new("Device", false),
    };

    private static readonly Dictionary<string, string> DeviceOnlyBlocks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GetCameraMediaUrl"] = "Device",
        ["SendCameraNotification"] = "Device",
    };

    public static bool TryGetDeviceOnly(string blockTypeId, out string devicePort) => DeviceOnlyBlocks.TryGetValue(blockTypeId, out devicePort!);

    public static bool TryGet(string blockTypeId, out ScannedWorkflowBlock block) => Blocks.TryGetValue(blockTypeId, out block);
}
