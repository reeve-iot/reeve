using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Cluster.Feeds;

internal sealed partial class PooledFeedStatePublisher(
    InfrastructureDeviceStateFeed stateFeed,
    InfrastructureTypedDeviceStateFeed typedFeed,
    IClusterBus bus,
    RemotePoolInstances remote,
    TimeProvider time,
    ILogger<PooledFeedStatePublisher> logger) : IHostedService, IRemoteRefreshObserver, IAsyncDisposable
{
    internal const int MaxKeys = 1024;
    internal const int MaxPayloadBytes = 64 * 1024 - 1024;
    internal static readonly TimeSpan DropWarningInterval = TimeSpan.FromMinutes(1);

    private readonly Lock gate = new();
    private readonly SemaphoreSlim signal = new(0, 1);
    private readonly CancellationTokenSource stop = new();

    [SingleNodeState("Latest-wins outbox of the changes this process ingested and has not yet published; only PooledFeedStateMessage messages cross replicas.")]
    private readonly Dictionary<OutboxKey, PooledFeedStateMessage> pending = [];

    [SingleNodeState("Arrival order of the keys held in the outbox of this process.")]
    private readonly Queue<OutboxKey> order = new();

    [SingleNodeState("The sources of this process whose last change was over the size cap, so that the Warning is given once until a change fits.")]
    private readonly HashSet<OutboxKey> oversize = [];

    private Func<DeviceStateSnapshot, CancellationToken, Task>? stateHandler;
    private InfrastructureTypedDeviceStateFeed.CanonicalStateHandler? typedHandler;
    private Task? loop;
    private bool feedSubscribed;
    private int stopped;
    private long droppedSinceWarning;
    private long? lastDropWarning;

    internal int Pending
    {
        get
        {
            lock (gate)
            {
                return pending.Count;
            }
        }
    }

    private bool Open => Volatile.Read(ref feedSubscribed) && remote.IsKnown;

    public void OnRefreshed(RemoteRefresh refresh) => Volatile.Write(ref feedSubscribed, refresh.FeedSubscribed);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        stateHandler = OnState;
        typedHandler = OnTyped;
        stateFeed.Subscribe(stateHandler);
        typedFeed.SubscribeCanonical(typedHandler);
        loop = Task.Run(() => DrainAsync(stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref stopped, 1) == 0)
        {
            if (stateHandler is not null)
            {
                stateFeed.Unsubscribe(stateHandler);
            }

            if (typedHandler is not null)
            {
                typedFeed.UnsubscribeCanonical(typedHandler);
            }

            await stop.CancelAsync().ConfigureAwait(false);
        }

        if (loop is not null)
        {
            try
            {
                await loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        stop.Dispose();
        signal.Dispose();
    }

    private Task OnState(DeviceStateSnapshot snapshot, CancellationToken cancellationToken)
    {
        Enqueue(PooledFeedStateMessage.OfState(snapshot));
        return Task.CompletedTask;
    }

    private Task OnTyped(
        TypedDeviceSnapshot snapshot,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
        InfrastructureTypedDeviceStateFeed.CanonicalStateStamp stamp,
        CancellationToken cancellationToken)
    {
        Enqueue(PooledFeedStateMessage.OfTyped(snapshot, new PooledFeedStamp(stamp.SourceId, stamp.Version)));
        return Task.CompletedTask;
    }

    private void Enqueue(PooledFeedStateMessage message)
    {
        if (!Open)
        {
            return;
        }

        var key = OutboxKey.Of(message);
        var dropped = 0L;
        lock (gate)
        {
            if (pending.ContainsKey(key))
            {
                pending[key] = message;
            }
            else if (pending.Count >= MaxKeys)
            {
                dropped = CountDropped();
            }
            else
            {
                pending[key] = message;
                order.Enqueue(key);
            }
        }

        if (dropped > 0)
        {
            LogOutboxFull(logger, dropped, MaxKeys);
        }

        Signal();
    }

    private long CountDropped()
    {
        droppedSinceWarning++;
        var now = time.GetTimestamp();
        if (lastDropWarning is { } last && time.GetElapsedTime(last, now) < DropWarningInterval)
        {
            return 0;
        }

        lastDropWarning = now;
        var count = droppedSinceWarning;
        droppedSinceWarning = 0;
        return count;
    }

    private void Signal()
    {
        try
        {
            if (signal.CurrentCount == 0)
            {
                signal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool TryTake(out PooledFeedStateMessage message)
    {
        lock (gate)
        {
            while (order.TryDequeue(out var key))
            {
                if (pending.Remove(key, out message!))
                {
                    return true;
                }
            }
        }

        message = null!;
        return false;
    }

    private async Task DrainAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            while (!cancellationToken.IsCancellationRequested && TryTake(out var message))
            {
                await PublishAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task PublishAsync(PooledFeedStateMessage message, CancellationToken cancellationToken)
    {
        if (!Open)
        {
            return;
        }

        var key = OutboxKey.Of(message);
        if (!Fits(message, key))
        {
            return;
        }

        try
        {
            await bus.PublishCountedAsync(ClusterChannels.PooledFeedStates, message, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            LogPublishFailed(logger, exception, message.LogicalDeviceId, message.SourceId);
        }
    }

    private bool Fits(PooledFeedStateMessage message, OutboxKey key)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonSerializerOptionsDefaults.CanonicalWire);
        if (bytes.Length <= MaxPayloadBytes)
        {
            lock (gate)
            {
                oversize.Remove(key);
            }

            return true;
        }

        bool first;
        lock (gate)
        {
            first = oversize.Add(key);
        }

        if (first)
        {
            LogOversize(logger, message.LogicalDeviceId, message.SourceId, MaxPayloadBytes);
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The outbox of device state changes for plugin pools on other replicas is full at {Keys} pending changes, a plain and a typed change of one source counting separately; {Dropped} changes it did not hold were dropped since the last warning, and the next change of each source corrects it.")]
    private static partial void LogOutboxFull(ILogger logger, long dropped, int keys);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A device state change of device {LogicalDeviceId:N}, source {SourceId}, is larger than the {Cap}-byte limit of the pooled feed channel and was dropped; further oversize changes of that source are not logged until one fits.")]
    private static partial void LogOversize(ILogger logger, Guid logicalDeviceId, string sourceId, int cap);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A device state change of device {LogicalDeviceId:N}, source {SourceId}, could not be published to plugin pools on other replicas.")]
    private static partial void LogPublishFailed(ILogger logger, Exception exception, Guid logicalDeviceId, string sourceId);

    private readonly record struct OutboxKey(string Kind, Guid LogicalDeviceId, string SourceId)
    {
        public static OutboxKey Of(PooledFeedStateMessage message) => new(message.Kind, message.LogicalDeviceId, message.SourceId);
    }
}
