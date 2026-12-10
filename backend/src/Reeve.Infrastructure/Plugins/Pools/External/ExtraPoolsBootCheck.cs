using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.Pools.External;

public static class ExtraPoolsBootCheck
{
    public static async Task EnforceAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        if (!services.GetRequiredService<IOwnershipCoordinationMode>().IsClustered)
        {
            return;
        }

        if (services.GetRequiredService<IOptions<PluginPoolsOptions>>().Value.EgressProxy is { IsSet: true })
        {
            throw new InvalidOperationException(
                "This host is clustered and Plugins:Pools:EgressProxy is set. A clustered host runs no pools that connect from outside, "
                + "so nothing would use the egress proxy address: remove the Plugins:Pools:EgressProxy section, or unset Coordination:Clustered.");
        }

        using var scope = services.CreateScope();
        var ids = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginPools
            .AsNoTracking()
            .OrderBy(pool => pool.Id)
            .Select(pool => pool.Id)
            .ToListAsync(cancellationToken);
        if (ids.Count > 0)
        {
            throw new InvalidOperationException(
                $"This host is clustered and has extra plugin pools ({string.Join(", ", ids)}). "
                + "A clustered host runs the default pool only: delete the pools on a host that is not clustered, or unset Coordination:Clustered.");
        }
    }
}
