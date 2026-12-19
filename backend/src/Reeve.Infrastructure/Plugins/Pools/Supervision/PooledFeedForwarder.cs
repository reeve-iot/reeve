using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed partial class PooledFeedForwarder(
    InfrastructureDeviceStateFeed stateFeed,
    InfrastructureTypedDeviceStateFeed typedFeed,
    PooledProxies proxies,
    IPluginDeviceOwnershipIndex ownership,
    GrainPoolCallers callers,
    ILogger<PooledFeedForwarder> logger,
    TimeProvider? clock = null) : IHostedService
{
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);

    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Lock warningGate = new();
    private Func<DeviceStateSnapshot, CancellationToken, Task>? stateHandler;
    private Func<TypedDeviceSnapshot, CancellationToken, Task>? typedHandler;
    private readonly Guid sender = Guid.NewGuid();
    private long sequence;
    private long? lastWarning;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        stateHandler = ForwardStateAsync;
        typedHandler = ForwardTypedAsync;
        stateFeed.Subscribe(stateHandler);
        typedFeed.Subscribe(typedHandler);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (stateHandler is not null)
        {
            stateFeed.Unsubscribe(stateHandler);
        }

        if (typedHandler is not null)
        {
            typedFeed.Unsubscribe(typedHandler);
        }

        return Task.CompletedTask;
    }

    private Task ForwardStateAsync(DeviceStateSnapshot snapshot, CancellationToken cancellationToken) =>
        ForwardAsync(
            FeedChannel.State,
            target => PluginFeedAdmission.Admits(ownership, target.InstanceId, target.Scope, snapshot.LogicalDeviceId, snapshot.SourceId),
            () => JsonSerializer.SerializeToUtf8Bytes(
                new StateSnapshotWire(snapshot.LogicalDeviceId, snapshot.SourceId, snapshot.StateJson, snapshot.CapturedAtUtc, snapshot.SourceTimestampUtc, snapshot.CanonicalState),
                PoolFeedJson.Default.StateSnapshotWire),
            snapshot.LogicalDeviceId);

    private Task ForwardTypedAsync(TypedDeviceSnapshot snapshot, CancellationToken cancellationToken) =>
        ForwardAsync(
            FeedChannel.Typed,
            target => PluginFeedAdmission.AdmitsTyped(ownership, target.InstanceId, target.Scope, snapshot.LogicalDeviceId, snapshot.SourceId, snapshot.DeviceType),
            () => JsonSerializer.SerializeToUtf8Bytes(
                new TypedSnapshotWire(snapshot.LogicalDeviceId, snapshot.SourceId, snapshot.DeviceType, snapshot.Online, snapshot.Properties, snapshot.CapturedAtUtc),
                PoolFeedJson.Default.TypedSnapshotWire),
            snapshot.LogicalDeviceId);

    private async Task ForwardAsync(FeedChannel channel, Func<PooledFeedTarget, bool> admits, Func<byte[]> write, Guid logicalDeviceId)
    {
        FeedDelivery? delivery = null;
        foreach (var target in proxies.FeedTargets)
        {
            if (!Subscribed(target.Feeds, channel) || !admits(target))
            {
                continue;
            }

            if (delivery is null)
            {
                var payload = write();
                if (payload.Length > PoolPayloadLimits.MaxEnvelopeBytes)
                {
                    WarnOversize(logicalDeviceId, payload.Length);
                    return;
                }

                delivery = new FeedDelivery(channel, payload, sender, Interlocked.Increment(ref sequence));
            }

            await SendAsync(target, delivery).ConfigureAwait(false);
        }
    }

    private static bool Subscribed(DeviceFeeds feeds, FeedChannel channel) => channel switch
    {
        FeedChannel.State => feeds.State,
        FeedChannel.Typed => feeds.Typed,
        _ => throw new InvalidOperationException($"The feed channel {channel} is not a known case."),
    };

    private async Task SendAsync(PooledFeedTarget target, FeedDelivery delivery)
    {
        try
        {
            await callers.For(target.PoolId).FeedAsync(target.InstanceId, delivery).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            LogDropped(logger, exception, target.InstanceId, target.PoolId);
        }
    }

    private void WarnOversize(Guid logicalDeviceId, int bytes)
    {
        lock (warningGate)
        {
            var now = time.GetTimestamp();
            if (lastWarning is { } last && time.GetElapsedTime(last, now) < WarningInterval)
            {
                return;
            }

            lastWarning = now;
        }

        LogOversize(logger, logicalDeviceId, bytes, PoolPayloadLimits.MaxEnvelopeBytes);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "A device state for the plugin instance {InstanceId} could not be sent to its pool {PoolId} and was dropped; the instance gets the next one.")]
    private static partial void LogDropped(ILogger logger, Exception exception, Guid instanceId, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A device state of device {LogicalDeviceId:N} is {Bytes} bytes, over the {Limit}-byte limit of one call to a plugin pool, and was not sent to the pooled plugins that subscribed to it. Further oversize states are not logged for a minute.")]
    private static partial void LogOversize(ILogger logger, Guid logicalDeviceId, int bytes, int limit);
}
