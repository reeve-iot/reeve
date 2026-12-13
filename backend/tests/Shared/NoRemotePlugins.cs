using Reeve.Infrastructure.Plugins.Cluster.PoolForward;

namespace Reeve.Tests.Shared;

internal sealed class NoRemotePlugins : IRemotePlugins
{
    public static readonly NoRemotePlugins Instance = new();

    public static Func<IRemotePlugins> Lookup { get; } = () => Instance;

    public bool TableKnown => true;

    public RemotePlugin? Find(Guid instanceId) => null;

    public IReadOnlyList<RemotePlugin> All() => [];

    public (Reeve.Application.Abstractions.ReplicaProcess Host, Guid PoolReplicaId)? HostOf(string poolId) => null;
}
