using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Types;

internal sealed class AlertTypeEndpoints : IPoolTypeEndpoints
{
    private static readonly System.Reflection.Assembly ActivatorAssembly = typeof(ActivatorUtilities).Assembly;

    private readonly ConditionalWeakTable<PoolTypeScope, SubscriberSlot> slots = new();

    public void Register(PoolSession session, PoolTypeHost types, PoolInstanceHost instances)
    {
        var json = PoolPluginJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;
        types.Handle(session, AlertTargets.Activate, json.AlertActivateRequest, empty, ActivateAsync, FaultOf);
        types.Handle(session, AlertTargets.Deliver, json.AlertDeliveryRequest, empty, DeliverAsync, FaultOf);
    }

    private static PoolCallException? FaultOf(Exception exception)
    {
        if (exception is PoolCallException)
        {
            return null;
        }

        var call = PluginFailures.ToCallException(exception);
        return new PoolCallException(call.Code, PoolCallLimits.CutMessage(call.Message));
    }

    private async Task<PoolEmpty> ActivateAsync(PoolTypeScope scope, AlertActivateRequest request, CancellationToken cancellationToken)
    {
        var known = await scope.Type.TypesAsync<ISystemAlertSubscriber>(cancellationToken).ConfigureAwait(false);
        var type = known.FirstOrDefault(candidate => string.Equals(candidate.FullName, request.SubscriberType, StringComparison.Ordinal))
            ?? throw new PoolCallException(PluginCallCodes.SubscriberUnknown, PoolCallLimits.CutMessage($"The plugin type exports no alert subscriber '{request.SubscriberType}'."));
        var slot = new SubscriberSlot();
        if (!slots.TryAdd(scope, slot))
        {
            throw new PoolCallException(PluginCallCodes.PluginArgumentInvalid, "The binding already holds a subscriber.");
        }

        var kept = false;
        try
        {
            var subscriber = Construct(type, scope);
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

    private static ISystemAlertSubscriber Construct(Type type, PoolTypeScope scope)
    {
        var logger = scope.HostServices.Logger;
        var provider = new SubscriberServices(scope.HostServices, new PoolSubscriberLoggerFactory(logger), logger);
        try
        {
            return (ISystemAlertSubscriber)ActivatorUtilities.CreateInstance(provider, type);
        }
        catch (Exception exception) when (exception.TargetSite?.Module.Assembly == ActivatorAssembly)
        {
            throw new PoolCallException(
                PluginCallCodes.FactoryFailed,
                PoolCallLimits.CutMessage($"The alert subscriber {type.FullName} cannot be constructed from the host services, a logger factory and a typed logger ({exception.GetType().Name})."));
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

    private sealed class SubscriberServices(IPluginHostServices host, ILoggerFactory loggerFactory, ILogger logger) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IPluginHostServices))
            {
                return host;
            }

            if (serviceType == typeof(ILoggerFactory))
            {
                return loggerFactory;
            }

            return serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(ILogger<>)
                ? Activator.CreateInstance(typeof(PoolSubscriberLogger<>).MakeGenericType(serviceType.GenericTypeArguments[0]), logger)
                : null;
        }
    }
}
