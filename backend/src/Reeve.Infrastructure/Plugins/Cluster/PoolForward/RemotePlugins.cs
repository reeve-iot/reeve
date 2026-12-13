using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class RemotePlugins(
    RemotePoolInstances instances,
    Func<PluginRegistry> registry,
    IPoolForward forward,
    PoolCallbackSessions callbacks,
    IOptions<ClusterOptions> cluster) : IRemotePlugins
{
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, PooledRemotePlugin> built = [];

    public bool TableKnown => instances.IsKnown;

    public RemotePlugin? Find(Guid instanceId) =>
        instances.EntryOf(instanceId) is { } entry ? Of(entry) : null;

    public (ReplicaProcess Host, Guid PoolReplicaId)? HostOf(string poolId) => instances.HostOf(poolId);

    public IReadOnlyList<RemotePlugin> All()
    {
        var entries = instances.Entries();
        Forget(entries.Select(entry => entry.InstanceId).ToHashSet());
        return [.. entries.Select(Of).OfType<RemotePlugin>()];
    }

    private void Forget(IReadOnlySet<Guid> current)
    {
        lock (gate)
        {
            foreach (var instanceId in built.Keys.Where(id => !current.Contains(id)).ToArray())
            {
                built.Remove(instanceId);
            }
        }
    }

    private RemotePlugin? Of(RemoteEntry entry) =>
        PluginOf(entry) is { } plugin
            ? new RemotePlugin(entry.InstanceId, entry.PluginTypeId, entry.PoolId, entry.HttpEndpoints, plugin)
            : null;

    private PooledRemotePlugin? PluginOf(RemoteEntry entry)
    {
        lock (gate)
        {
            if (built.TryGetValue(entry.InstanceId, out var held) && held.Key == entry.Key)
            {
                held.ReadBuild(entry);
                return held;
            }

            if (registry().Find(entry.PluginTypeId) is not PooledPluginFactory factory)
            {
                built.Remove(entry.InstanceId);
                return null;
            }

            var created = factory.CreateRemote(entry, forward, instances.Forget, cluster.Value.StatusReportInterval, callbacks);
            built[entry.InstanceId] = created;
            return created;
        }
    }
}
