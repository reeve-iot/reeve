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
        var pools = services.GetRequiredService<IOptions<PluginPoolsOptions>>().Value;
        var launches = services.GetRequiredService<PoolLaunches>();
        if (services.GetRequiredService<IOwnershipCoordinationMode>().IsClustered)
        {
            await EnforceClusteredAsync(services, pools, launches, cancellationToken);
        }

        if (!launches.LaunchesDefault && pools.Default.Token is { } token)
        {
            await EnforceDefaultTokenAsync(services, token, cancellationToken);
        }
    }

    private static async Task EnforceClusteredAsync(
        IServiceProvider services, PluginPoolsOptions pools, PoolLaunches launches, CancellationToken cancellationToken)
    {
        if (!launches.LaunchesDefault)
        {
            throw new InvalidOperationException(
                "This host is clustered and Plugins:Pools:Default:Launch is None. A clustered host launches its own default pool on every replica: "
                + "set Plugins:Pools:Default:Launch to Child, or unset Coordination:Clustered.");
        }

        if (pools.EgressProxy is { IsSet: true })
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

    private static async Task EnforceDefaultTokenAsync(IServiceProvider services, string token, CancellationToken cancellationToken)
    {
        var hash = PoolTokens.Hash(token);
        using var scope = services.CreateScope();
        var shared = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginPools
            .AsNoTracking()
            .Where(pool => pool.TokenHash == hash)
            .OrderBy(pool => pool.Id)
            .Select(pool => pool.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (shared is not null)
        {
            throw new InvalidOperationException(PoolTokens.SharedWithDefault($"The pool '{shared}'"));
        }
    }
}
