using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Feeds;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Feeds;

internal sealed class PoolStateFeeds : IAsyncDisposable
{
    private readonly Guid instanceId;
    private readonly ILogger logger;
    private readonly PoolFeedSubscriptions<DeviceStateSnapshot> state;
    private readonly PoolFeedSubscriptions<TypedDeviceSnapshot> typed;
    private readonly Lock orderGate = new();
    private readonly Dictionary<(FeedChannel Channel, PluginFeedItemKey Key), (Guid Sender, long Sequence)> latest = [];

    public PoolStateFeeds(Guid instanceId, TimeProvider clock, ILogger logger)
    {
        this.instanceId = instanceId;
        this.logger = logger;
        state = new PoolFeedSubscriptions<DeviceStateSnapshot>(instanceId, "device-state", snapshot => new PluginFeedItemKey(snapshot.LogicalDeviceId, snapshot.SourceId), clock, logger);
        typed = new PoolFeedSubscriptions<TypedDeviceSnapshot>(instanceId, "typed device-state", snapshot => new PluginFeedItemKey(snapshot.LogicalDeviceId, snapshot.SourceId), clock, logger);
        State = new StateFeed(state);
        Typed = new TypedFeed(typed);
    }

    public IDeviceStateFeed State { get; }

    public ITypedDeviceStateFeed Typed { get; }

    public DeviceFeeds? Observe(PluginDeviceTypeScope granted) =>
        state.Any || typed.Any
            ? new DeviceFeeds(state.Any, typed.Any, granted.IsAllTypes, granted.IsAllTypes ? [] : [.. granted.ToNames()])
            : null;

    public void Deliver(FeedDelivery delivery)
    {
        try
        {
            switch (delivery.Channel)
            {
                case FeedChannel.State:
                    var stateWire = JsonSerializer.Deserialize(delivery.Payload.Span, PoolFeedJson.Default.StateSnapshotWire) ?? throw new JsonException("The state snapshot is empty.");
                    if (Newest(delivery, new PluginFeedItemKey(stateWire.LogicalDeviceId, stateWire.SourceId)))
                    {
                        state.Enqueue(StateOf(stateWire));
                    }

                    break;
                case FeedChannel.Typed:
                    var typedWire = JsonSerializer.Deserialize(delivery.Payload.Span, PoolFeedJson.Default.TypedSnapshotWire) ?? throw new JsonException("The typed snapshot is empty.");
                    if (Newest(delivery, new PluginFeedItemKey(typedWire.LogicalDeviceId, typedWire.SourceId)))
                    {
                        typed.Enqueue(TypedOf(typedWire));
                    }

                    break;
                default:
                    throw new InvalidOperationException($"The feed channel {delivery.Channel} is not a known case.");
            }
        }
        catch (JsonException exception)
        {
            PoolFeedLog.Malformed(logger, exception, delivery.Channel.ToString(), instanceId);
        }
    }

    private bool Newest(FeedDelivery delivery, PluginFeedItemKey key)
    {
        lock (orderGate)
        {
            if (latest.TryGetValue((delivery.Channel, key), out var held) && held.Sender == delivery.Sender && held.Sequence >= delivery.Sequence)
            {
                return false;
            }

            latest[(delivery.Channel, key)] = (delivery.Sender, delivery.Sequence);
            return true;
        }
    }

    public ValueTask DisposeAsync()
    {
        state.Dispose();
        typed.Dispose();
        return ValueTask.CompletedTask;
    }

    private static DeviceStateSnapshot StateOf(StateSnapshotWire wire) =>
        new(wire.LogicalDeviceId, wire.SourceId, wire.StateJson, wire.CapturedAtUtc, wire.SourceTimestampUtc)
        {
            CanonicalState = wire.CanonicalState,
        };

    private static TypedDeviceSnapshot TypedOf(TypedSnapshotWire wire) =>
        new(
            wire.LogicalDeviceId,
            wire.SourceId,
            wire.DeviceType,
            wire.Online,
            wire.Properties.ToDictionary(pair => pair.Key, pair => pair.Value),
            wire.CapturedAtUtc);

    private sealed class StateFeed(PoolFeedSubscriptions<DeviceStateSnapshot> table) : IDeviceStateFeed
    {
        public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) => table.Subscribe(handler);

        public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) => table.Unsubscribe(handler);
    }

    private sealed class TypedFeed(PoolFeedSubscriptions<TypedDeviceSnapshot> table) : ITypedDeviceStateFeed
    {
        public void Subscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler) => table.Subscribe(handler);

        public void Unsubscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler) => table.Unsubscribe(handler);
    }
}
