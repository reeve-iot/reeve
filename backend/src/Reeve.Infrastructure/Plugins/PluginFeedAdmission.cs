using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static class PluginFeedAdmission
{
    public static bool Admits(IPluginDeviceOwnershipIndex ownership, Guid instanceId, PluginDeviceTypeScope scope, Guid logicalDeviceId, string sourceId)
    {
        if (ownership.TryGet(instanceId, sourceId, out var own) && own.LogicalDeviceId == logicalDeviceId)
        {
            return true;
        }

        return ownership.TryGetSource(logicalDeviceId, sourceId, out var other) && scope.Admits(other.DeviceType);
    }

    public static bool AdmitsTyped(IPluginDeviceOwnershipIndex ownership, Guid instanceId, PluginDeviceTypeScope scope, Guid logicalDeviceId, string sourceId, string deviceType)
    {
        if (ownership.TryGet(instanceId, sourceId, out var own) && own.LogicalDeviceId == logicalDeviceId)
        {
            return true;
        }

        return ownership.TryGetSource(logicalDeviceId, sourceId, out _) && scope.Admits(deviceType);
    }
}
