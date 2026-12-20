namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public interface IPoolClientWithdrawal
{
    Task WithdrawAsync(string poolId, CancellationToken cancellationToken);
}
