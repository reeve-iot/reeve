using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
