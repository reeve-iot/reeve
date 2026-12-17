namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public interface IPoolClientFactory
{
    Task<IPoolClient> CreateAsync(string poolId, string tokenFingerprint, CancellationToken cancellationToken);
}
