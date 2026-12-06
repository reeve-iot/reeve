using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Feeds;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

internal sealed class DeviceFeeds : IDisposable
{
    private static readonly Guid DeviceId = Guid.Parse("2d4f6a81-3b5c-4e7d-9f01-a2b3c4d5e6f7");

    private readonly Guid instanceId;
    private readonly PluginDeviceOwnershipIndex ownership = new();
    private readonly InfrastructureDeviceStateFeed stateSource = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);
    private readonly InfrastructureTypedDeviceStateFeed typedSource = new(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
    private readonly PluginScopedDeviceStateFeed stateFeed;
    private readonly PluginScopedTypedDeviceStateFeed typedFeed;

    public DeviceFeeds(Guid instanceId, PluginDeviceTypeScope scope)
    {
        this.instanceId = instanceId;
        State = new FeedEndpointRig.ObservedStateFeed(stateSource);
        Typed = new FeedEndpointRig.ObservedTypedFeed(typedSource);
        stateFeed = new PluginScopedDeviceStateFeed(instanceId, scope, ownership, State, NullLogger.Instance, TimeProvider.System);
        typedFeed = new PluginScopedTypedDeviceStateFeed(instanceId, scope, ownership, Typed, NullLogger.Instance, TimeProvider.System);
    }

    public IDeviceStateFeed ScopedState => stateFeed;

    public ITypedDeviceStateFeed ScopedTyped => typedFeed;

    public FeedEndpointRig.ObservedStateFeed State { get; }

    public FeedEndpointRig.ObservedTypedFeed Typed { get; }

    public Task PublishStateAsync(string sourceId, string stateJson)
    {
        Own(sourceId);
        return stateSource.PublishAsync(new DeviceStateSnapshot(DeviceId, sourceId, stateJson, DateTimeOffset.UtcNow, null), CancellationToken.None);
    }

    public Task PublishForeignStateAsync(string sourceId, string deviceType, string stateJson)
    {
        var foreignDeviceId = Guid.NewGuid();
        ownership.Upsert(sourceId, new OwnedDevice(Guid.NewGuid(), foreignDeviceId, deviceType));
        return stateSource.PublishAsync(new DeviceStateSnapshot(foreignDeviceId, sourceId, stateJson, DateTimeOffset.UtcNow, null), CancellationToken.None);
    }

    public Task PublishTypedAsync(string sourceId, string deviceType, bool online, IReadOnlyDictionary<string, JsonElement> properties)
    {
        Own(sourceId);
        return typedSource.PublishAsync(new TypedDeviceSnapshot(DeviceId, sourceId, deviceType, online, properties, DateTimeOffset.UtcNow), CancellationToken.None);
    }

    public void Dispose()
    {
        stateFeed.Dispose();
        typedFeed.Dispose();
    }

    private void Own(string sourceId) => ownership.Upsert(sourceId, new OwnedDevice(instanceId, DeviceId, "lock"));
}
