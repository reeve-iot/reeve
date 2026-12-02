using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;

internal static class PooledFeedLimits
{
    public const int MaxSubscriptionsPerInstance = 8;

    public static readonly TimeSpan DeliveryDeadline = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);
}

internal sealed partial class PooledFeedSubscription : IAsyncDisposable, IPooledHandleRelease
{
    private readonly PooledBinding binding;
    private readonly Guid subscriptionId;
    private readonly IDeviceReadAccess access;
    private readonly IPoolReplicas replicas;
    private readonly PooledHandles handles;
    private readonly TimeProvider timeProvider;
    private readonly ILogger logger;
    private readonly string owner;
    private readonly Func<DeviceStateSnapshot, CancellationToken, Task>? stateRelay;
    private readonly Func<TypedDeviceSnapshot, CancellationToken, Task>? typedRelay;
    private readonly object warningGate = new();
    private long? lastWarning;
    private int disposed;

    public PooledFeedSubscription(
        PooledBinding binding,
        Guid subscriptionId,
        FeedKind kind,
        IDeviceReadAccess access,
        IPoolReplicas replicas,
        PooledHandles handles,
        TimeProvider timeProvider,
        ILogger logger)
    {
        this.binding = binding;
        this.subscriptionId = subscriptionId;
        this.access = access;
        this.replicas = replicas;
        this.handles = handles;
        this.timeProvider = timeProvider;
        this.logger = logger;
        owner = binding.InstanceId.ToString("N");
        switch (kind)
        {
            case FeedKind.State:
                stateRelay = DeliverStateAsync;
                break;
            case FeedKind.Typed:
                typedRelay = DeliverTypedAsync;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "The feed kind is not known.");
        }
    }

    public void Start()
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        if (stateRelay is not null)
        {
            access.StateFeed.Subscribe(stateRelay);
        }
        else
        {
            access.TypedStateFeed.Subscribe(typedRelay!);
        }

        if (Volatile.Read(ref disposed) != 0)
        {
            Unsubscribe();
        }
    }

    public void ReleaseNow()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            Unsubscribe();
        }
    }

    public ValueTask DisposeAsync()
    {
        ReleaseNow();
        return ValueTask.CompletedTask;
    }

    private void Unsubscribe()
    {
        if (stateRelay is not null)
        {
            access.StateFeed.Unsubscribe(stateRelay);
        }
        else
        {
            access.TypedStateFeed.Unsubscribe(typedRelay!);
        }
    }

    private Task DeliverStateAsync(DeviceStateSnapshot snapshot, CancellationToken cancellationToken) =>
        DeliverAsync(
            FeedTargets.State,
            new StateDeliveryRequest(
                binding.InstanceId,
                subscriptionId,
                new StateSnapshotWire(snapshot.LogicalDeviceId, snapshot.SourceId, snapshot.StateJson, snapshot.CapturedAtUtc, snapshot.SourceTimestampUtc, snapshot.CanonicalState)),
            PoolFeedJson.Default.StateDeliveryRequest,
            snapshot.LogicalDeviceId,
            snapshot.SourceId,
            cancellationToken);

    private Task DeliverTypedAsync(TypedDeviceSnapshot snapshot, CancellationToken cancellationToken) =>
        DeliverAsync(
            FeedTargets.Typed,
            new TypedDeliveryRequest(
                binding.InstanceId,
                subscriptionId,
                new TypedSnapshotWire(snapshot.LogicalDeviceId, snapshot.SourceId, snapshot.DeviceType, snapshot.Online, snapshot.Properties, snapshot.CapturedAtUtc)),
            PoolFeedJson.Default.TypedDeliveryRequest,
            snapshot.LogicalDeviceId,
            snapshot.SourceId,
            cancellationToken);

    private async Task DeliverAsync<TRequest>(
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        Guid logicalDeviceId,
        string sourceId,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        PoolReplica? replica;
        try
        {
            replica = replicas.Find(binding.ReplicaId);
        }
        catch (Exception exception)
        {
            LogDropped(logger, exception.GetType().Name, binding.InstanceId, sourceId);
            return;
        }

        if (replica is null || replica.Lost.IsCancellationRequested)
        {
            return;
        }

        FeedDeliveryResponse response;
        try
        {
            response = await replica.Caller.CallAsync(
                target,
                request,
                requestInfo,
                PoolFeedJson.Default.FeedDeliveryResponse,
                new PoolCallOptions(PooledFeedLimits.DeliveryDeadline, Owner: owner),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            LogDropped(logger, exception.GetType().Name, binding.InstanceId, sourceId);
            return;
        }
        catch (PoolCallException exception) when (exception.Code == PoolCallCodes.SessionEnded)
        {
            LogDropped(logger, exception.Code, binding.InstanceId, sourceId);
            return;
        }
        catch (PoolCallException exception)
        {
            WarnOnce(exception.Code, logicalDeviceId, sourceId);
            return;
        }
        catch (Exception exception)
        {
            WarnOnce(exception.GetType().Name, logicalDeviceId, sourceId);
            return;
        }

        if (!response.Known)
        {
            await handles.CloseAsync(binding, subscriptionId).ConfigureAwait(false);
        }
    }

    private void WarnOnce(string reason, Guid logicalDeviceId, string sourceId)
    {
        lock (warningGate)
        {
            var now = timeProvider.GetTimestamp();
            if (lastWarning is { } last && timeProvider.GetElapsedTime(last, now) < PooledFeedLimits.WarningInterval)
            {
                return;
            }

            lastWarning = now;
        }

        LogUndelivered(logger, binding.InstanceId, logicalDeviceId, sourceId, reason);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A device state update of the plugin instance {InstanceId:N} was not delivered to its pool and was dropped ({Reason}): device {LogicalDeviceId:N}, source {SourceId}. Further drops of this subscription are not logged for a minute.")]
    private static partial void LogUndelivered(ILogger logger, Guid instanceId, Guid logicalDeviceId, string sourceId, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A device state update of the plugin instance {InstanceId:N} was dropped on its way to the pool ({Reason}): source {SourceId}.")]
    private static partial void LogDropped(ILogger logger, string reason, Guid instanceId, string sourceId);
}
