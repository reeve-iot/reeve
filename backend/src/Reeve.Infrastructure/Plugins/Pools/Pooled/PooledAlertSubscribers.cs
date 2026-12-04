using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledAlertSubscribers(IPooledScopes scopes, Func<IPoolReplicas> replicas, TimeProvider time, ILoggerFactory loggers)
{
    public PooledAlertSubscriber Create(PluginAlertSubscriberType entry, IPluginHostServices hostServices)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(hostServices);
        var owner = entry.Pooled ?? throw new InvalidOperationException("The alert subscriber entry does not belong to a plugin type that runs in a pool.");
        return new PooledAlertSubscriber(owner, entry.Name, hostServices, scopes, replicas, time, loggers.CreateLogger<PooledAlertSubscriber>());
    }
}
