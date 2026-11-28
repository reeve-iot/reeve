using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginDeviceVisibility
{
    public static bool IsVisible(
        Guid pluginInstanceId,
        PluginDeviceTypeScope scope,
        IPluginDeviceOwnershipIndex ownershipIndex,
        Guid deviceId,
        string? deviceType)
    {
        if (ownershipIndex.TryGetByLogicalId(deviceId, out var owned) && owned.PluginInstanceId == pluginInstanceId)
            return true;

        return deviceType is not null && scope.Admits(deviceType);
    }

    public static string? ResolveStoredType(IPluginDeviceOwnershipIndex ownershipIndex, Guid deviceId) =>
        ownershipIndex.TryGetByLogicalId(deviceId, out var owned) ? owned.DeviceType : null;
}
