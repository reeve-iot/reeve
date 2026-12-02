using System.Text.Json;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolDeviceReadAccess(Guid instanceId, HostCalls calls) : IDeviceReadAccess
{
    public IDeviceStateFeed StateFeed { get; } = new UnavailableDeviceStateFeed();

    public ITypedDeviceStateFeed TypedStateFeed { get; } = new UnavailableTypedDeviceStateFeed();

    public IPluginDeviceMetadata DeviceMetadata { get; } = new PoolDeviceMetadata(instanceId, calls);

    public async Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetVisibleDevicesAsync(CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            HostTargets.DevicesVisible,
            new DevicesVisibleRequest(instanceId, null),
            PoolPluginJson.Default.DevicesVisibleRequest,
            PoolPluginJson.Default.DeviceListResponse,
            ct).ConfigureAwait(false);
        return ReadSummaries(answer.Devices, HostTargets.DevicesVisible);
    }

    public async Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetVisibleDevicesForUserAsync(Guid userId, CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            HostTargets.DevicesVisible,
            new DevicesVisibleRequest(instanceId, userId),
            PoolPluginJson.Default.DevicesVisibleRequest,
            PoolPluginJson.Default.DeviceListResponse,
            ct).ConfigureAwait(false);
        return ReadSummaries(answer.Devices, HostTargets.DevicesVisible);
    }

    public async Task<IReadOnlyCollection<TypedDeviceDetailResponse>> GetVisibleDevicesForUserAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(deviceIds);
        var answer = await calls.CallAsync(
            HostTargets.DevicesDetails,
            new DevicesDetailsRequest(instanceId, userId, deviceIds.ToList()),
            PoolPluginJson.Default.DevicesDetailsRequest,
            PoolPluginJson.Default.DeviceListResponse,
            ct).ConfigureAwait(false);
        var details = Read<IReadOnlyCollection<TypedDeviceDetailResponse>>(answer.Devices, HostTargets.DevicesDetails);
        return details.Select(WithClrValues).ToList();
    }

    public async Task<TypedDeviceDetailResponse?> GetDeviceAsync(Guid deviceId, CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            HostTargets.DevicesGet,
            new DevicesGetRequest(instanceId, deviceId),
            PoolPluginJson.Default.DevicesGetRequest,
            PoolPluginJson.Default.DeviceResponse,
            ct).ConfigureAwait(false);
        return answer.Device is { } device ? WithClrValues(Read<TypedDeviceDetailResponse>(device, HostTargets.DevicesGet)) : null;
    }

    private static IReadOnlyCollection<TypedDeviceSummaryResponse> ReadSummaries(JsonElement devices, string target) =>
        Read<IReadOnlyCollection<TypedDeviceSummaryResponse>>(devices, target).Select(WithClrValues).ToList();

    private static T Read<T>(JsonElement element, string target)
    {
        try
        {
            return PoolContractJson.FromElement<T>(element);
        }
        catch (PoolCallException exception)
        {
            throw HostCalls.ToPluginException(exception, target);
        }
    }

    private static TypedDeviceSummaryResponse WithClrValues(TypedDeviceSummaryResponse device) =>
        device with { UnmappedProperties = ClrValues(device.UnmappedProperties) };

    private static TypedDeviceDetailResponse WithClrValues(TypedDeviceDetailResponse device) =>
        device with { UnmappedProperties = ClrValues(device.UnmappedProperties) };

    private static List<UnmappedPropertyResponse> ClrValues(IReadOnlyCollection<UnmappedPropertyResponse> properties) =>
        properties
            .Select(property => property.CurrentValue is JsonElement value ? property with { CurrentValue = PoolJsonValues.ToClr(value) } : property)
            .ToList();
}
