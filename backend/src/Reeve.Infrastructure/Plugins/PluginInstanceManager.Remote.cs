using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginInstanceManager
{
    public bool HasRemoteInstanceOf(string pluginTypeId) =>
        RemoteInstances().Any(remote => string.Equals(remote.PluginTypeId, pluginTypeId, StringComparison.Ordinal));

    private RemotePlugin? RemoteOf(Guid instanceId) =>
        remotePlugins?.Invoke().Find(instanceId) is { } remote && IsHandedOut(remote) ? remote : null;

    private IEnumerable<RemotePlugin> RemoteInstances() =>
        remotePlugins?.Invoke().All().Where(IsHandedOut) ?? [];

    private T? RemoteCapability<T>(Guid instanceId)
        where T : class =>
        RemoteOf(instanceId) is { } remote ? PluginCapabilities.Of<T>(remote.Plugin) : null;

    private IEnumerable<(Guid InstanceId, T Plugin)> RemoteCapabilities<T>()
        where T : class =>
        RemoteInstances()
            .Select(remote => (remote.InstanceId, Plugin: PluginCapabilities.Of<T>(remote.Plugin)))
            .Where(item => item.Plugin is not null)
            .Select(item => (item.InstanceId, item.Plugin!));

    private IHttpEndpointPlugin? RemoteEndpointPlugin(string pluginTypeId) =>
        RemoteInstances()
            .Where(remote => remote.HttpEndpoints && string.Equals(remote.PluginTypeId, pluginTypeId, StringComparison.Ordinal))
            .Select(remote => PluginCapabilities.Of<IHttpEndpointPlugin>(remote.Plugin))
            .FirstOrDefault(endpoint => endpoint is not null);

    private bool IsHandedOut(RemotePlugin remote) =>
        eligibility.IsEligible
        && !runningPlugins.ContainsKey(remote.InstanceId)
        && poolHostRule.Holds(remote.PoolId)
        && remote.Plugin is PooledInstance pooled
        && pooled.AssignedElsewhere() is null;
}
