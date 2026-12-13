using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.Feeds;

internal sealed partial class PooledFeedStateReceiver : IDisposable
{
    private readonly IClusterBus bus;
    private readonly InfrastructureTypedDeviceStateFeed localTyped;
    private readonly ILogger<PooledFeedStateReceiver> logger;
    private readonly Lock sync = new();
    private readonly Lock versionSync = new();
    private readonly SemaphoreSlim typedDelivery = new(1, 1);
    private readonly ConcurrentDictionary<Func<DeviceStateSnapshot, CancellationToken, Task>, bool> stateHandlers = new();
    private readonly ConcurrentDictionary<Func<TypedDeviceSnapshot, CancellationToken, Task>, bool> typedHandlers = new();
    private readonly InfrastructureTypedDeviceStateFeed.CanonicalStateHandler localTypedHandler;

    [SingleNodeState("Highest typed state version seen per source in this process, from the local canonical feed and from foreign messages; it grows with the number of sources of the fleet.")]
    private readonly Dictionary<Guid, long> versions = [];

    private IDisposable? busSubscription;
    private bool disposed;

    public PooledFeedStateReceiver(
        IClusterBus bus,
        InfrastructureTypedDeviceStateFeed localTyped,
        ILogger<PooledFeedStateReceiver> logger)
    {
        this.bus = bus;
        this.localTyped = localTyped;
        this.logger = logger;
        localTypedHandler = OnLocalTyped;
        State = new ForeignState(this);
        Typed = new ForeignTyped(this);
    }

    public IDeviceStateFeed State { get; }

    public ITypedDeviceStateFeed Typed { get; }

    internal bool Listening
    {
        get
        {
            lock (sync)
            {
                return busSubscription is not null;
            }
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            Stop();
            stateHandlers.Clear();
            typedHandlers.Clear();
        }
    }

    private void Added()
    {
        lock (sync)
        {
            if (disposed || busSubscription is not null)
            {
                return;
            }

            busSubscription = bus.Subscribe<PooledFeedStateMessage>(ClusterChannels.PooledFeedStates, DispatchAsync);
            localTyped.SubscribeCanonical(localTypedHandler);
        }
    }

    private void Removed()
    {
        lock (sync)
        {
            if (stateHandlers.IsEmpty && typedHandlers.IsEmpty)
            {
                Stop();
            }
        }
    }

    private void Stop()
    {
        if (busSubscription is null)
        {
            return;
        }

        busSubscription.Dispose();
        busSubscription = null;
        localTyped.UnsubscribeCanonical(localTypedHandler);
    }

    private Task OnLocalTyped(
        TypedDeviceSnapshot snapshot,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
        InfrastructureTypedDeviceStateFeed.CanonicalStateStamp stamp,
        CancellationToken cancellationToken)
    {
        Advance(stamp.SourceId, stamp.Version);
        return Task.CompletedTask;
    }

    private bool Advance(Guid sourceId, long version)
    {
        lock (versionSync)
        {
            if (versions.TryGetValue(sourceId, out var held) && version <= held)
            {
                return false;
            }

            versions[sourceId] = version;
            return true;
        }
    }

    private Task DispatchAsync(PooledFeedStateMessage message, CancellationToken cancellationToken) =>
        message?.Kind switch
        {
            PooledFeedKinds.State => DeliverStateAsync(message, cancellationToken),
            PooledFeedKinds.Typed when message.Stamp is { } stamp => DeliverNewestTypedAsync(message, stamp, cancellationToken),
            _ => Task.CompletedTask,
        };

    private async Task DeliverNewestTypedAsync(PooledFeedStateMessage message, PooledFeedStamp stamp, CancellationToken cancellationToken)
    {
        await typedDelivery.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Advance(stamp.SourceId, stamp.Version))
            {
                await DeliverTypedAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            typedDelivery.Release();
        }
    }

    private async Task DeliverStateAsync(PooledFeedStateMessage message, CancellationToken cancellationToken)
    {
        var snapshot = message.ToState();
        foreach (var handler in stateHandlers.Keys)
        {
            try
            {
                await handler(snapshot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogHandlerFailed(logger, exception, message.LogicalDeviceId);
            }
        }
    }

    private async Task DeliverTypedAsync(PooledFeedStateMessage message, CancellationToken cancellationToken)
    {
        var snapshot = message.ToTyped();
        foreach (var handler in typedHandlers.Keys)
        {
            try
            {
                await handler(snapshot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogHandlerFailed(logger, exception, message.LogicalDeviceId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A handler of a device state received from another replica failed for device {LogicalDeviceId:N}.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, Guid logicalDeviceId);

    private sealed class ForeignState(PooledFeedStateReceiver owner) : IDeviceStateFeed
    {
        public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
        {
            if (owner.stateHandlers.TryAdd(handler, true))
            {
                owner.Added();
            }
        }

        public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
        {
            if (owner.stateHandlers.TryRemove(handler, out _))
            {
                owner.Removed();
            }
        }
    }

    private sealed class ForeignTyped(PooledFeedStateReceiver owner) : ITypedDeviceStateFeed
    {
        public void Subscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler)
        {
            if (owner.typedHandlers.TryAdd(handler, true))
            {
                owner.Added();
            }
        }

        public void Unsubscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler)
        {
            if (owner.typedHandlers.TryRemove(handler, out _))
            {
                owner.Removed();
            }
        }
    }
}

internal sealed class MergedDeviceStateFeed(IDeviceStateFeed local, IDeviceStateFeed foreign) : IDeviceStateFeed
{
    public void Subscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
    {
        local.Subscribe(handler);
        foreign.Subscribe(handler);
    }

    public void Unsubscribe(Func<DeviceStateSnapshot, CancellationToken, Task> handler)
    {
        local.Unsubscribe(handler);
        foreign.Unsubscribe(handler);
    }
}

internal sealed class MergedTypedDeviceStateFeed(ITypedDeviceStateFeed local, ITypedDeviceStateFeed foreign) : ITypedDeviceStateFeed
{
    public void Subscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler)
    {
        local.Subscribe(handler);
        foreign.Subscribe(handler);
    }

    public void Unsubscribe(Func<TypedDeviceSnapshot, CancellationToken, Task> handler)
    {
        local.Unsubscribe(handler);
        foreign.Unsubscribe(handler);
    }
}
