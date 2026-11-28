using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Devices;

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

    public Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetVisibleDevicesAsync(CancellationToken ct) =>
        GetVisibleDevicesForUserAsync(systemUserId, ct);

    public async Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetVisibleDevicesForUserAsync(Guid userId, CancellationToken ct)
    {
        var all = await deviceService.GetTypedDevicesAsync(userId, ct);
        return all.Where(d => IsVisible(d.Id, d.DeviceType)).ToArray();
    }

    public async Task<IReadOnlyCollection<TypedDeviceDetailResponse>> GetVisibleDevicesForUserAsync(
        Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken ct)
    {
        if (deviceIds.Count == 0)
            return Array.Empty<TypedDeviceDetailResponse>();

        var devices = await deviceService.GetTypedDevicesBulkAsync(userId, deviceIds, ct);
        return devices.Where(d => IsVisible(d.Id, d.DeviceType)).ToArray();
    }

    public async Task<TypedDeviceDetailResponse?> GetDeviceAsync(Guid deviceId, CancellationToken ct)
    {
        if (!IsVisible(deviceId, ResolveStoredType(deviceId)))
            return null;

        var detail = await deviceService.GetTypedDeviceAsync(systemUserId, deviceId, ct);
        return IsVisible(deviceId, detail.DeviceType) ? detail : null;
    }

    private bool IsVisible(Guid deviceId, string? deviceType) =>
        PluginDeviceVisibility.IsVisible(pluginInstanceId, scope, ownershipIndex, deviceId, deviceType);

    private string? ResolveStoredType(Guid deviceId) =>
        PluginDeviceVisibility.ResolveStoredType(ownershipIndex, deviceId);
}
