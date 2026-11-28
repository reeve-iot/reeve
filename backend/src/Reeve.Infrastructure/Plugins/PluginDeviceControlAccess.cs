using System.Text.Json;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginDeviceControlAccess(
    Guid pluginInstanceId,
    Guid systemUserId,
    PluginDeviceTypeScope scope,
    IPluginDeviceOwnershipIndex ownershipIndex,
    IDeviceService deviceService) : IDeviceControlAccess
{
    public Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken ct) =>
        SendCanonicalCommandForUserAsync(systemUserId, deviceId, request, ct);

    public Task<DeviceCommandResponse> SetRawPropertiesAsync(Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken ct)
    {
        EnsureControllable(deviceId);
        return deviceService.SetRawPropertiesAsync(systemUserId, deviceId, properties, ct);
    }

    public Task<DeviceCommandResponse> SendCanonicalCommandForUserAsync(Guid userId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken ct)
    {
        EnsureControllable(deviceId);
        return deviceService.SendCanonicalCommandAsync(userId, deviceId, request, ct);
    }

    private void EnsureControllable(Guid deviceId)
    {
        if (!ownershipIndex.TryGetByLogicalId(deviceId, out var owned))
            throw new PluginPermissionDeniedException(PluginPermissions.DevicesControl, "Unknown device.");

        if (owned.PluginInstanceId == pluginInstanceId) return;

        if (!scope.Admits(owned.DeviceType))
            throw new PluginPermissionDeniedException(PluginPermissions.DevicesControl);
    }
}
