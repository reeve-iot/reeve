using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginInstanceManager
{
    public bool RemoteTableUnknown => !remotePlugins().TableKnown;

    public bool HasRemoteInstanceOf(string pluginTypeId) =>
        RemoteInstances().Any(remote => string.Equals(remote.PluginTypeId, pluginTypeId, StringComparison.Ordinal));

    public bool IsSingleCopy(Guid instanceId) =>
        GetPluginTypeId(instanceId) is { } pluginTypeId && poolHostRule.SingleCopyFor(pluginTypeId);

    private RemotePlugin? RemoteOf(Guid instanceId) =>
        remotePlugins().Find(instanceId) is { } remote && IsHandedOut(remote) ? remote : null;

    private IEnumerable<RemotePlugin> RemoteInstances() =>
        remotePlugins().All().Where(IsHandedOut);

    private T? RemoteCapability<T>(Guid instanceId)
        where T : class =>
        RemoteOf(instanceId) is { } remote ? PluginCapabilities.Of<T>(remote.Plugin) : null;

    private IEnumerable<(Guid InstanceId, T Plugin)> RemoteCapabilities<T>()
        where T : class =>
        RemoteInstances()
            .Select(remote => (remote.InstanceId, Plugin: PluginCapabilities.Of<T>(remote.Plugin)))
            .Where(item => item.Plugin is not null)
            .Select(item => (item.InstanceId, item.Plugin!));

    private static List<(Guid InstanceId, T Plugin)> WithRemote<T>(
        IReadOnlyCollection<(Guid InstanceId, T Plugin)> local, IEnumerable<(Guid InstanceId, T Plugin)> remote)
    {
        var seen = local.Select(item => item.InstanceId).ToHashSet();
        return [.. local, .. remote.Where(item => seen.Add(item.InstanceId))];
    }

    private IHttpEndpointPlugin? RemoteEndpointPlugin(string pluginTypeId) =>
        RemoteInstances()
            .Where(remote => remote.HttpEndpoints && string.Equals(remote.PluginTypeId, pluginTypeId, StringComparison.Ordinal))
            .Select(remote => PluginCapabilities.Of<IHttpEndpointPlugin>(remote.Plugin))
            .FirstOrDefault(endpoint => endpoint is not null);

    private bool IsHandedOut(RemotePlugin remote) =>
        eligibility.IsEligible
        && !runningPlugins.ContainsKey(remote.InstanceId)
        && remote.Plugin switch
        {
            Reeve.Infrastructure.Plugins.Pools.Supervision.GrainPooledInstance supervised => supervised.AssignedElsewhere() is null,
            PooledInstance forwarded => poolHostRule.Holds(remote.PoolId) && forwarded.AssignedElsewhere() is null,
            _ => false,
        };
}
