using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IPooledAlertSubscribers
{
    ISystemAlertSubscriber Create(PluginAlertSubscriberType entry, IPluginHostServices hostServices);
}

internal sealed class PooledAlertSubscribers(ITypeScopes scopes, IPoolAssignments assignments, TimeProvider time, ILoggerFactory loggers) : IPooledAlertSubscribers
{
    ISystemAlertSubscriber IPooledAlertSubscribers.Create(PluginAlertSubscriberType entry, IPluginHostServices hostServices) => Create(entry, hostServices);

    public PooledAlertSubscriber Create(PluginAlertSubscriberType entry, IPluginHostServices hostServices)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(hostServices);
        var owner = entry.Pooled ?? throw new InvalidOperationException("The alert subscriber entry does not belong to a plugin type that runs in a pool.");
        var subscriber = new PooledAlertSubscriber(owner, entry.Name, hostServices, scopes, assignments, time, loggers.CreateLogger<PooledAlertSubscriber>());
        subscriber.StartEnsuring();
        return subscriber;
    }
}
