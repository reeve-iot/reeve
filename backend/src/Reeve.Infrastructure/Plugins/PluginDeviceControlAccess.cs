using System.Text.Json;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginDeviceControlAccess(
    Guid pluginInstanceId,
    Guid systemUserId,
    PluginDeviceTypeScope scope,
    IPluginDeviceOwnershipIndex ownershipIndex,
    IDeviceService deviceService) : IDeviceControlAccess
{
    public Task<DeviceCommandResult> SendCanonicalCommandAsync(Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken ct) =>
        SendCanonicalCommandForUserAsync(systemUserId, deviceId, request, ct);

    public async Task<DeviceCommandResult> SetRawPropertiesAsync(Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken ct)
    {
        EnsureControllable(deviceId);
        return PluginFacadeRecordMapper.ToRecord(await deviceService.SetRawPropertiesAsync(systemUserId, deviceId, properties, ct));
    }

    public async Task<DeviceCommandResult> SendCanonicalCommandForUserAsync(Guid userId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken ct)
    {
        EnsureControllable(deviceId);
        return PluginFacadeRecordMapper.ToRecord(await deviceService.SendCanonicalCommandAsync(userId, deviceId, request, ct));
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
