using Reeve.Infrastructure.Plugins.Cluster.PoolForward;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

internal sealed class FakeRemotePlugins : IRemotePlugins
{
    private readonly Dictionary<Guid, RemotePlugin> held = [];

    public bool TableKnown { get; set; } = true;

    public void Add(RemotePlugin remote) => held[remote.InstanceId] = remote;

    public RemotePlugin? Find(Guid instanceId) => held.GetValueOrDefault(instanceId);

    public List<RemotePlugin> Extra { get; } = [];

    public IReadOnlyList<RemotePlugin> All() => [.. held.Values, .. Extra];

    public Dictionary<string, (Reeve.Application.Abstractions.ReplicaProcess Host, Guid PoolReplicaId)> Hosts { get; } = [];

    public (Reeve.Application.Abstractions.ReplicaProcess Host, Guid PoolReplicaId)? HostOf(string poolId) => Hosts.TryGetValue(poolId, out var host) ? host : null;
}
