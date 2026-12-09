using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginScopedDeviceStateFeed(
    Guid pluginInstanceId,
    PluginDeviceTypeScope scope,
    IPluginDeviceOwnershipIndex ownershipIndex,
    IDeviceStateFeed inner,
    ILogger logger,
    TimeProvider? timeProvider = null) : IDeviceStateFeed, IDisposable
{
    private readonly ConcurrentDictionary<Func<DeviceStateSnapshot, CancellationToken, Task>, Subscription> relays = new();
    private readonly TimeProvider queueTimeProvider = timeProvider ?? TimeProvider.System;
    private int disposed;
    private readonly System.Threading.Lock subscriptionLock = new();
    internal int PendingSubscriptions => relays.Count;

    public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
    {
        lock (subscriptionLock)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (relays.ContainsKey(handler)) return;
            var queue = new PluginFeedSubscriberQueue<DeviceStateSnapshot>(
                pluginInstanceId, "device-state", handler, snapshot => new PluginFeedItemKey(snapshot.LogicalDeviceId, snapshot.SourceId), logger, queueTimeProvider);
            Func<DeviceStateSnapshot, CancellationToken, Task> relay = (snapshot, _) =>
            {
                if (Volatile.Read(ref disposed) == 0 && ShouldDeliver(snapshot)) queue.Enqueue(snapshot);
                return Task.CompletedTask;
            };
            relays[handler] = new Subscription(relay, queue);
            inner.Subscribe(relay);
        }
    }

    public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
    {
        lock (subscriptionLock)
        {
            if (relays.TryRemove(handler, out var subscription))
            {
                inner.Unsubscribe(subscription.Relay);
                subscription.Queue.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (subscriptionLock)
        {
            if (disposed != 0) return;
            Volatile.Write(ref disposed, 1);
            foreach (var handler in relays.Keys) Unsubscribe(handler);
        }
    }

    private bool ShouldDeliver(DeviceStateSnapshot snapshot)
    {
        if (ownershipIndex.TryGet(pluginInstanceId, snapshot.SourceId, out var own)
            && own.LogicalDeviceId == snapshot.LogicalDeviceId) return true;
        return ownershipIndex.TryGetSource(snapshot.LogicalDeviceId, snapshot.SourceId, out var other) && scope.Admits(other.DeviceType);
    }

    private sealed record Subscription(Func<DeviceStateSnapshot, CancellationToken, Task> Relay, PluginFeedSubscriberQueue<DeviceStateSnapshot> Queue);
}
