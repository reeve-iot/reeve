using System.Text.Json;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolDeviceReadAccess(Guid instanceId, HostCalls calls, Func<PoolStateFeeds?> feeds) : IDeviceReadAccess
{
    public IDeviceStateFeed StateFeed => Feeds().State;

    public ITypedDeviceStateFeed TypedStateFeed => Feeds().Typed;

    public IPluginDeviceMetadata DeviceMetadata { get; } = new PoolDeviceMetadata(instanceId, calls);

    public async Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetVisibleDevicesAsync(CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            DeviceTargets.Visible,
            new DevicesVisibleRequest(instanceId, null),
            PoolPluginJson.Default.DevicesVisibleRequest,
            PoolPluginJson.Default.DeviceListResponse,
            ct).ConfigureAwait(false);
        return ReadSummaries(answer.Devices, DeviceTargets.Visible);
    }

    public async Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetVisibleDevicesForUserAsync(Guid userId, CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            DeviceTargets.Visible,
            new DevicesVisibleRequest(instanceId, userId),
            PoolPluginJson.Default.DevicesVisibleRequest,
            PoolPluginJson.Default.DeviceListResponse,
            ct).ConfigureAwait(false);
        return ReadSummaries(answer.Devices, DeviceTargets.Visible);
    }

    public async Task<IReadOnlyCollection<TypedDeviceDetailResponse>> GetVisibleDevicesForUserAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(deviceIds);
        var answer = await calls.CallAsync(
            DeviceTargets.Details,
            new DevicesDetailsRequest(instanceId, userId, deviceIds.ToList()),
            PoolPluginJson.Default.DevicesDetailsRequest,
            PoolPluginJson.Default.DeviceListResponse,
            ct).ConfigureAwait(false);
        var details = Read<IReadOnlyCollection<TypedDeviceDetailResponse>>(answer.Devices, DeviceTargets.Details);
        return details.Select(WithClrValues).ToList();
    }

    public async Task<TypedDeviceDetailResponse?> GetDeviceAsync(Guid deviceId, CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            DeviceTargets.Get,
            new DevicesGetRequest(instanceId, deviceId),
            PoolPluginJson.Default.DevicesGetRequest,
            PoolPluginJson.Default.DeviceResponse,
            ct).ConfigureAwait(false);
        return answer.Device is { } device ? WithClrValues(Read<TypedDeviceDetailResponse>(device, DeviceTargets.Get)) : null;
    }

    private PoolStateFeeds Feeds() =>
        feeds() ?? throw new ObjectDisposedException(nameof(IDeviceReadAccess));

    private static IReadOnlyCollection<TypedDeviceSummaryResponse> ReadSummaries(JsonElement devices, string target) =>
        Read<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices, target).Select(WithClrValues).ToList();

    private static T Read<T>(JsonElement element, string target) => PoolAnswers.Read<T>(element, target);

    private static TypedDeviceSummaryResponse WithClrValues(TypedDeviceSummaryResponse device) =>
        device with { UnmappedProperties = ClrValues(device.UnmappedProperties) };

    private static TypedDeviceDetailResponse WithClrValues(TypedDeviceDetailResponse device) =>
        device with { UnmappedProperties = ClrValues(device.UnmappedProperties) };

    private static List<UnmappedPropertyResponse> ClrValues(IReadOnlyCollection<UnmappedPropertyResponse> properties) =>
        properties
            .Select(property => property.CurrentValue is JsonElement value ? property with { CurrentValue = PoolJsonValues.ToClr(value) } : property)
            .ToList();
}
