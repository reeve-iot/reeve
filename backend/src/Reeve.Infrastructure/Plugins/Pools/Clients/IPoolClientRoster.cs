using Orleans;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed record ConnectedPool(string PoolId, IClusterClient Client);

public interface IPoolClientRoster
{
    IReadOnlyList<ConnectedPool> Connected();

    Task NextConnectionAsync(CancellationToken cancellationToken);
}
