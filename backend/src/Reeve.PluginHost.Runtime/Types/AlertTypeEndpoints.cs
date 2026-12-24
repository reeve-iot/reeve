using System.Runtime.CompilerServices;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Types;

internal sealed class AlertTypeEndpoints : IPoolTypeEndpoints
{
    private readonly ConditionalWeakTable<PoolTypeScope, SubscriberSlot> slots = new();

    public void Register(IPoolHandlers handlers, PoolTypeHost types, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;
        types.Handle(handlers, AlertTargets.Activate, json.AlertActivateRequest, empty, ActivateAsync);
        types.Handle(handlers, AlertTargets.Deliver, json.AlertDeliveryRequest, empty, DeliverAsync);
    }

    private async Task<PoolEmpty> ActivateAsync(PoolTypeScope scope, AlertActivateRequest request, CancellationToken cancellationToken)
    {
        var known = await scope.Type.AlertSubscribersAsync(cancellationToken).ConfigureAwait(false);
        var activated = known.FirstOrDefault(candidate => string.Equals(candidate.Name, request.SubscriberType, StringComparison.Ordinal))
            ?? throw new PoolCallException(PluginCallCodes.SubscriberUnknown, $"The plugin type exports no alert subscriber '{request.SubscriberType}'.");
        var slot = new SubscriberSlot();
        if (!slots.TryAdd(scope, slot))
        {
            throw new PoolCallException(PluginCallCodes.PluginArgumentInvalid, "The binding already holds a subscriber.");
        }

        var kept = false;
        try
        {
            var subscriber = activated.Create(scope.HostServices);
            var holder = new SubscriberHolder(subscriber);
            slot.Subscriber = subscriber;
            try
            {
                await scope.OwnAsync(holder).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                throw new PoolCallException(PluginCallCodes.InstanceUnknown, "The binding closed while its subscriber was activated.");
            }

            kept = true;
            return new PoolEmpty();
        }
        finally
        {
            if (!kept)
            {
                slots.Remove(scope);
            }
        }
    }

    private async Task<PoolEmpty> DeliverAsync(PoolTypeScope scope, AlertDeliveryRequest request, CancellationToken cancellationToken)
    {
        var subscriber = (slots.TryGetValue(scope, out var slot) ? slot.Subscriber : null)
            ?? throw new PoolCallException(PluginCallCodes.SubscriberUnknown, "The binding holds no activated subscriber.");
        await subscriber.OnAlertRaisedAsync(request.Alert, cancellationToken).ConfigureAwait(false);
        return new PoolEmpty();
    }

    private sealed class SubscriberSlot
    {
        public ISystemAlertSubscriber? Subscriber { get; set; }
    }

    private sealed class SubscriberHolder(ISystemAlertSubscriber subscriber) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            switch (subscriber)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable disposable:
                    disposable.Dispose();
                    break;
            }
        }
    }
}
