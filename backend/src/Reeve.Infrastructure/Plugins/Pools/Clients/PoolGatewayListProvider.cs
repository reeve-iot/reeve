using Orleans.Messaging;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed class PoolGatewayListProvider(string poolId, IPoolMembership membership, string expectedBuild, PoolClientView view, TimeSpan maxStaleness) : IGatewayListProvider
{
    public TimeSpan MaxStaleness => maxStaleness;

    public bool IsUpdatable => true;

    public Task InitializeGatewayListProvider() => Task.CompletedTask;

    public async Task<IList<Uri>> GetGateways()
    {
        PoolRows rows;
        try
        {
            rows = PoolRows.Judge(await membership.ReadAllAsync(poolId, CancellationToken.None).ConfigureAwait(false), expectedBuild);
        }
        catch (Exception exception)
        {
            view.SetRows(new PoolRows.Unreadable(exception.Message));
            throw;
        }

        view.SetRows(rows);
        return rows switch
        {
            PoolRows.Gateways gateways => [.. gateways.Items.Select(gateway => gateway.Uri)],
            _ => [],
        };
    }
}
