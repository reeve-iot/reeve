using Orleans;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed record ConnectedPool(string PoolId, IClusterClient Client);

public interface IPoolClientRoster
{
    IReadOnlyList<ConnectedPool> Connected();

    IReadOnlySet<string> Known();

    Task NextConnectionAsync(CancellationToken cancellationToken);
}

public interface IPoolClientRemovals
{
    void BeforeRemoval(Func<string, IClusterClient, Task> handler);
}
