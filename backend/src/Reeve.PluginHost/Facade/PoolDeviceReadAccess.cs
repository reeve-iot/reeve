using System.Text.Json;
using Reeve.Contracts.Devices;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Feeds;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolDeviceReadAccess(HostCallIdentity identity, HostCalls calls, Func<PoolStateFeeds?> feeds) : IDeviceReadAccess
{
    public IDeviceStateFeed StateFeed => identity.ForInstance ? Feeds().State : RefusedFeed.Instance;

    public ITypedDeviceStateFeed TypedStateFeed => identity.ForInstance ? Feeds().Typed : RefusedFeed.Instance;

    public IPluginDeviceMetadata DeviceMetadata { get; } = new PoolDeviceMetadata(identity.SubjectId, calls);

    public async Task<IReadOnlyCollection<DeviceSummary>> GetVisibleDevicesAsync(CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            DeviceTargets.Visible,
            new DevicesVisibleRequest(identity.SubjectId, null),
            PoolPluginJson.Default.DevicesVisibleRequest,
            PoolPluginJson.Default.DeviceListResponse,
            ct).ConfigureAwait(false);
        return ReadSummaries(answer.Devices, DeviceTargets.Visible);
    }

    public async Task<IReadOnlyCollection<DeviceSummary>> GetVisibleDevicesForUserAsync(Guid userId, CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            DeviceTargets.Visible,
            new DevicesVisibleRequest(identity.SubjectId, userId),
            PoolPluginJson.Default.DevicesVisibleRequest,
            PoolPluginJson.Default.DeviceListResponse,
            ct).ConfigureAwait(false);
        return ReadSummaries(answer.Devices, DeviceTargets.Visible);
    }

    public async Task<IReadOnlyCollection<DeviceDetail>> GetVisibleDevicesForUserAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(deviceIds);
        var answer = await calls.CallAsync(
            DeviceTargets.Details,
            new DevicesDetailsRequest(identity.SubjectId, userId, deviceIds.ToList()),
            PoolPluginJson.Default.DevicesDetailsRequest,
            PoolPluginJson.Default.DeviceListResponse,
            ct).ConfigureAwait(false);
        var details = Read<IReadOnlyCollection<DeviceDetail>>(answer.Devices, DeviceTargets.Details);
        return details.Select(WithClrValues).ToList();
    }

    public async Task<DeviceDetail?> GetDeviceAsync(Guid deviceId, CancellationToken ct)
    {
        var answer = await calls.CallAsync(
            DeviceTargets.Get,
            new DevicesGetRequest(identity.SubjectId, deviceId),
            PoolPluginJson.Default.DevicesGetRequest,
            PoolPluginJson.Default.DeviceResponse,
            ct).ConfigureAwait(false);
        return answer.Device is { } device ? WithClrValues(Read<DeviceDetail>(device, DeviceTargets.Get)) : null;
    }

    private PoolStateFeeds Feeds() =>
        feeds() ?? throw new ObjectDisposedException(nameof(IDeviceReadAccess));

    private static IReadOnlyCollection<DeviceSummary> ReadSummaries(JsonElement devices, string target) =>
        Read<IReadOnlyCollection<DeviceSummary>>(devices, target).Select(WithClrValues).ToList();

    private static T Read<T>(JsonElement element, string target) => PoolAnswers.Read<T>(element, target);

    private static DeviceSummary WithClrValues(DeviceSummary device) =>
        device with { UnmappedProperties = ClrValues(device.UnmappedProperties) };

    private static DeviceDetail WithClrValues(DeviceDetail device) =>
        device with { UnmappedProperties = ClrValues(device.UnmappedProperties) };

    private static List<DeviceUnmappedProperty> ClrValues(IReadOnlyCollection<DeviceUnmappedProperty> properties) =>
        properties
            .Select(property => property.CurrentValue is JsonElement value ? property with { CurrentValue = PoolJsonValues.ToClr(value) } : property)
            .ToList();

    private sealed class RefusedFeed : IDeviceStateFeed, ITypedDeviceStateFeed
    {
        public static readonly RefusedFeed Instance = new();

        public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) => throw Refusal();

        public void Subscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler) => throw Refusal();

        public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
        {
        }

        public void Unsubscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler)
        {
        }

        private static NotSupportedException Refusal() => new("A state feed belongs to a plugin instance.");
    }
}
