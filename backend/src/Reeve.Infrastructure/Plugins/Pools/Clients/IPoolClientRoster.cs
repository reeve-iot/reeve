using Orleans;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed record ConnectedPool(string PoolId, IClusterClient Client);

public interface IPoolClientRoster
{
    IReadOnlyList<ConnectedPool> Connected();

    IReadOnlySet<string> Known();

    Task NextConnectionAsync(CancellationToken cancellationToken);
}
