using Reeve.Infrastructure.Automations.Blocks;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal readonly record struct ScannedWorkflowBlock(string DevicePort, bool IsWrite, bool IsTarget = false, string? FixedKey = null);

internal static class ScannedWorkflowBlocks
{
    private const string DevicePort = "Device";
    public const string KeyPort = "CanonicalCapabilityKey";

    private static readonly Dictionary<string, ScannedWorkflowBlock> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SetProperty"] = new(PropertyBlockTargets.TargetInput, true, true),
        ["AdjustProperty"] = new(PropertyBlockTargets.TargetInput, true, true),
        ["AdjustHue"] = new(AdjustHueBlockFactory.LightInput, true, FixedKey: AdjustHueBlockFactory.ColorKey),
        ["GetProperty"] = new(PropertyBlockTargets.TargetInput, false, true),
        ["WaitForProperty"] = new(PropertyBlockTargets.TargetInput, false, true),
        ["SetDeviceState"] = new("DeviceId", true),
        ["GetDeviceBoolProperty"] = new(DevicePort, false),
        ["GetDeviceStringProperty"] = new(DevicePort, false),
        ["GetDeviceIntProperty"] = new(DevicePort, false),
        ["GetDeviceNumberProperty"] = new(DevicePort, false),
    };

    private static readonly Dictionary<string, string> DeviceOnlyBlocks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GetCameraMediaUrl"] = DevicePort,
        ["SendCameraNotification"] = DevicePort,
    };

    public static bool TryGetDeviceOnly(string blockTypeId, out string devicePort) => DeviceOnlyBlocks.TryGetValue(blockTypeId, out devicePort!);

    public static bool TryGet(string blockTypeId, out ScannedWorkflowBlock block) => Blocks.TryGetValue(blockTypeId, out block);
}
