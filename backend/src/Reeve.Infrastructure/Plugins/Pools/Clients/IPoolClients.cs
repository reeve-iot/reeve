namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public interface IPoolClients
{
    PoolClientResult For(string poolId);
}
