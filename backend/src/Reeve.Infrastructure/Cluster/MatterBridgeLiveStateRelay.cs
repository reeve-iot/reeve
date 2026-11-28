using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Cluster;

public sealed class MatterBridgeLiveStateRelay : IMatterBridgeLiveStateRelay, IDisposable
{
    public sealed record MatterBridgeLiveStateHint(MatterBridgeLiveState State);
    internal const int MaxForwardedFrameBytes = 64 * 1024;
    private readonly IClusterBus bus;
    private readonly ILogger<MatterBridgeLiveStateRelay> logger;
    private readonly object sync = new();
    [SingleNodeState("Local handlers and reconcile callbacks for the bridge link held by this process; state values cross replicas on the cluster bus.")]
    private readonly ConcurrentDictionary<Guid, (Func<MatterBridgeLiveState, CancellationToken, Task> Handler, Func<CancellationToken, Task>? Reconcile)> subscribers = new();
    private IDisposable? busSubscription;

    public MatterBridgeLiveStateRelay(IClusterBus bus, ILogger<MatterBridgeLiveStateRelay> logger)
    {
        this.bus = bus;
        this.logger = logger;
    }

    public async ValueTask<bool> TryPublishAsync(MatterBridgeLiveState state, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(state, JsonSerializerOptionsDefaults.CanonicalWire);
            if (bytes.Length > MaxForwardedFrameBytes - 1024)
            {
                logger.LogWarning("Matter bridge live state for device {DeviceId} exceeded the {Cap}-byte relay cap and was dropped.", state.LogicalDeviceId, MaxForwardedFrameBytes);
                return false;
            }
            return await bus.PublishCountedAsync(ClusterChannels.MatterBridgeLiveState, new MatterBridgeLiveStateHint(state), ct).ConfigureAwait(false) > 0;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Matter bridge live state for device {DeviceId} could not be relayed.", state.LogicalDeviceId);
            return false;
        }
    }

    public IDisposable Subscribe(Func<MatterBridgeLiveState, CancellationToken, Task> handler, Func<CancellationToken, Task>? onReconcile = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var key = Guid.NewGuid();
        lock (sync)
        {
            subscribers[key] = (handler, onReconcile);
            busSubscription ??= bus.Subscribe<MatterBridgeLiveStateHint>(ClusterChannels.MatterBridgeLiveState, DispatchAsync, ReconcileAsync);
        }
        return new Subscription(this, key);
    }

    private async Task DispatchAsync(MatterBridgeLiveStateHint hint, CancellationToken ct)
    {
        foreach (var subscriber in subscribers.Values)
        {
            try { await subscriber.Handler(hint.State, ct).ConfigureAwait(false); }
            catch (Exception ex) { logger.LogWarning(ex, "A Matter bridge live-state subscriber failed for device {DeviceId}.", hint.State.LogicalDeviceId); }
        }
    }

    private async Task ReconcileAsync(CancellationToken ct)
    {
        foreach (var subscriber in subscribers.Values)
        {
            if (subscriber.Reconcile is null) continue;
            try { await subscriber.Reconcile(ct).ConfigureAwait(false); }
            catch (Exception ex) { logger.LogWarning(ex, "Matter bridge live-state reconnect reconciliation failed."); }
        }
    }

    private void Remove(Guid key)
    {
        lock (sync)
        {
            subscribers.TryRemove(key, out _);
            if (subscribers.IsEmpty)
            {
                busSubscription?.Dispose();
                busSubscription = null;
            }
        }
    }

    public void Dispose()
    {
        lock (sync) { busSubscription?.Dispose(); busSubscription = null; subscribers.Clear(); }
    }

    private sealed class Subscription(MatterBridgeLiveStateRelay owner, Guid key) : IDisposable
    {
        public void Dispose() => owner.Remove(key);
    }
}
