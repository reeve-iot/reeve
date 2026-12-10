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
        if (services.GetRequiredService<IOwnershipCoordinationMode>().IsClustered)
        {
            await EnforceClusteredAsync(services, pools, cancellationToken);
        }

        if (pools.Default.Launch == DefaultPoolLaunch.None && pools.Default.Token is { } token)
        {
            await EnforceDefaultTokenAsync(services, token, cancellationToken);
        }
    }

    private static async Task EnforceClusteredAsync(IServiceProvider services, PluginPoolsOptions pools, CancellationToken cancellationToken)
    {
        if (pools.Default.Launch == DefaultPoolLaunch.None)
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
            throw new InvalidOperationException(
                $"Plugins:Pools:Default:Token is the token of the pool '{shared}'. Every pool has a token of its own: "
                + "give the default pool a token of its own, or rotate the token of that pool.");
        }
    }
}
