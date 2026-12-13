using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal interface IPooledAlertSubscribers
{
    ISystemAlertSubscriber Create(PluginAlertSubscriberType entry, IPluginHostServices hostServices);
}

internal sealed class PooledAlertSubscribers(IPooledScopes scopes, Func<IPoolReplicas> replicas, IPoolAssignments assignments, IPoolHostRefusals refusals, PooledAlertForwarding forwarding, TimeProvider time, ILoggerFactory loggers) : IPooledAlertSubscribers
{
    ISystemAlertSubscriber IPooledAlertSubscribers.Create(PluginAlertSubscriberType entry, IPluginHostServices hostServices) => Create(entry, hostServices);

    public PooledAlertSubscriber Create(PluginAlertSubscriberType entry, IPluginHostServices hostServices)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(hostServices);
        var owner = entry.Pooled ?? throw new InvalidOperationException("The alert subscriber entry does not belong to a plugin type that runs in a pool.");
        return new PooledAlertSubscriber(owner, entry.Name, hostServices, scopes, replicas, assignments, refusals, forwarding, time, loggers.CreateLogger<PooledAlertSubscriber>());
    }
}
