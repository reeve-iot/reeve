using Reeve.Application.Plugins;
using Reeve.Contracts.Devices;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginDeviceReadAccess(
    Guid pluginInstanceId,
    Guid systemUserId,
    PluginDeviceTypeScope scope,
    IPluginDeviceOwnershipIndex ownershipIndex,
    IDeviceService deviceService,
    IDeviceStateFeed stateFeed,
    ITypedDeviceStateFeed typedStateFeed,
    IPluginDeviceMetadata deviceMetadata) : IDeviceReadAccess
{
    public IDeviceStateFeed StateFeed { get; } = stateFeed;
    public ITypedDeviceStateFeed TypedStateFeed { get; } = typedStateFeed;
    public IPluginDeviceMetadata DeviceMetadata { get; } = deviceMetadata;

    public Task<IReadOnlyCollection<DeviceSummary>> GetVisibleDevicesAsync(CancellationToken ct) =>
        GetVisibleDevicesForUserAsync(systemUserId, ct);

    public async Task<IReadOnlyCollection<DeviceSummary>> GetVisibleDevicesForUserAsync(Guid userId, CancellationToken ct)
    {
        var all = await deviceService.GetTypedDevicesAsync(userId, ct);
        return all.Where(d => IsVisible(d.Id, d.DeviceType)).ToRecords();
    }

    public async Task<IReadOnlyCollection<DeviceDetail>> GetVisibleDevicesForUserAsync(
        Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken ct)
    {
        if (deviceIds.Count == 0)
            return Array.Empty<DeviceDetail>();

        var devices = await deviceService.GetTypedDevicesBulkAsync(userId, deviceIds, ct);
        return devices.Where(d => IsVisible(d.Id, d.DeviceType)).ToRecords();
    }

    public async Task<DeviceDetail?> GetDeviceAsync(Guid deviceId, CancellationToken ct)
    {
        if (!IsVisible(deviceId, ResolveStoredType(deviceId)))
            return null;

        var detail = await deviceService.GetTypedDeviceAsync(systemUserId, deviceId, ct);
        return IsVisible(deviceId, detail.DeviceType) ? PluginFacadeRecordMapper.ToRecord(detail) : null;
    }

    private bool IsVisible(Guid deviceId, string? deviceType) =>
        PluginDeviceVisibility.IsVisible(pluginInstanceId, scope, ownershipIndex, deviceId, deviceType);

    private string? ResolveStoredType(Guid deviceId) =>
        PluginDeviceVisibility.ResolveStoredType(ownershipIndex, deviceId);
}
