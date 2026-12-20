using Orleans;
using Orleans.Runtime.MembershipService;

namespace Reeve.Infrastructure.Plugins.Pools.ClusterStore;

public static class MembershipTableReads
{
    public static async Task<MembershipTableData> ReadAllOrEmptyAsync(this AdoNetClusteringTable table, CancellationToken cancellationToken)
    {
        try
        {
            return await table.ReadAllAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException)
        {
            return new MembershipTableData([], new TableVersion(0, string.Empty));
        }
    }
}
