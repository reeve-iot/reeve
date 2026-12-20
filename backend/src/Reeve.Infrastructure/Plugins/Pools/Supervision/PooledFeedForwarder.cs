using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginAbstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Pools.Supervision;

internal sealed partial class PooledFeedForwarder(
    InfrastructureDeviceStateFeed stateFeed,
    InfrastructureTypedDeviceStateFeed typedFeed,
    PooledProxies proxies,
    PooledFeedScopes scopes,
    IPluginDeviceOwnershipIndex ownership,
    GrainPoolCallers callers,
    ILogger<PooledFeedForwarder> logger,
    TimeProvider? clock = null) : IHostedService
{
    private static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(1);

    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Lock warningGate = new();
    private Func<DeviceStateSnapshot, CancellationToken, Task>? stateHandler;
    private InfrastructureTypedDeviceStateFeed.CanonicalStateHandler? typedHandler;
    private readonly Guid sender = Guid.NewGuid();
    private long sequence;
    private long? lastWarning;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        stateHandler = ForwardStateAsync;
        typedHandler = ForwardTypedAsync;
        stateFeed.Subscribe(stateHandler);
        typedFeed.SubscribeCanonical(typedHandler);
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
            typedFeed.UnsubscribeCanonical(typedHandler);
        }

        return Task.CompletedTask;
    }

    private Task ForwardStateAsync(DeviceStateSnapshot snapshot, CancellationToken cancellationToken) =>
        ForwardAsync(
            FeedChannel.State,
            (target, scope) => PluginFeedAdmission.Admits(ownership, target.InstanceId, scope, snapshot.LogicalDeviceId, snapshot.SourceId),
            () => JsonSerializer.SerializeToUtf8Bytes(
                new StateSnapshotWire(snapshot.LogicalDeviceId, snapshot.SourceId, snapshot.StateJson, snapshot.CapturedAtUtc, snapshot.SourceTimestampUtc, snapshot.CanonicalState),
                PoolFeedJson.Default.StateSnapshotWire),
            snapshot.LogicalDeviceId);

    private Task ForwardTypedAsync(
        TypedDeviceSnapshot snapshot,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> canonicalState,
        InfrastructureTypedDeviceStateFeed.CanonicalStateStamp stamp,
        CancellationToken cancellationToken) =>
        ForwardAsync(
            FeedChannel.Typed,
            (target, scope) => PluginFeedAdmission.AdmitsTyped(ownership, target.InstanceId, scope, snapshot.LogicalDeviceId, snapshot.SourceId, snapshot.DeviceType),
            () => JsonSerializer.SerializeToUtf8Bytes(
                new TypedSnapshotWire(snapshot.LogicalDeviceId, snapshot.SourceId, snapshot.DeviceType, snapshot.Online, snapshot.Properties, snapshot.CapturedAtUtc, stamp.SourceId, stamp.Version),
                PoolFeedJson.Default.TypedSnapshotWire),
            snapshot.LogicalDeviceId);

    private async Task ForwardAsync(FeedChannel channel, Func<PooledFeedTarget, PluginDeviceTypeScope, bool> admits, Func<byte[]> write, Guid logicalDeviceId)
    {
        FeedDelivery? delivery = null;
        foreach (var target in proxies.FeedTargets)
        {
            if (scopes.Of(target.PluginTypeId) is not { } scope || !admits(target, scope))
            {
                continue;
            }

            var caller = callers.For(target.PoolId);
            if (!caller.IsConnected)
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

            await SendAsync(caller, target, delivery).ConfigureAwait(false);
        }
    }

    private async Task SendAsync(GrainPoolCaller caller, PooledFeedTarget target, FeedDelivery delivery)
    {
        try
        {
            await caller.FeedAsync(target.InstanceId, delivery).ConfigureAwait(false);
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
