using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Feeds;

internal sealed class PoolStateFeeds : IAsyncDisposable
{
    private readonly PoolFeedTable<DeviceStateSnapshot> stateTable;
    private readonly PoolFeedTable<TypedDeviceSnapshot> typedTable;

    public PoolStateFeeds(Guid instanceId, HostCalls calls, ILogger logger)
    {
        stateTable = new PoolFeedTable<DeviceStateSnapshot>(instanceId, FeedKind.State, calls, logger);
        typedTable = new PoolFeedTable<TypedDeviceSnapshot>(instanceId, FeedKind.Typed, calls, logger);
        State = new StateFeed(stateTable);
        Typed = new TypedFeed(typedTable);
    }

    public IDeviceStateFeed State { get; }

    public ITypedDeviceStateFeed Typed { get; }

    public Task<bool> DeliverAsync(Guid subscriptionId, DeviceStateSnapshot snapshot, CancellationToken cancellationToken) =>
        stateTable.DeliverAsync(subscriptionId, snapshot, cancellationToken);

    public Task<bool> DeliverAsync(Guid subscriptionId, TypedDeviceSnapshot snapshot, CancellationToken cancellationToken) =>
        typedTable.DeliverAsync(subscriptionId, snapshot, cancellationToken);

    public ValueTask DisposeAsync()
    {
        stateTable.Dispose();
        typedTable.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class StateFeed(PoolFeedTable<DeviceStateSnapshot> table) : IDeviceStateFeed
    {
        public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) => table.Subscribe(handler);

        public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler) => table.Unsubscribe(handler);
    }

    private sealed class TypedFeed(PoolFeedTable<TypedDeviceSnapshot> table) : ITypedDeviceStateFeed
    {
        public void Subscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler) => table.Subscribe(handler);

        public void Unsubscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler) => table.Unsubscribe(handler);
    }
}
